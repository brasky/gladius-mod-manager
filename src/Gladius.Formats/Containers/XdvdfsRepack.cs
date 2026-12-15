using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gladius.Formats.Containers;

/// <summary>For each original disc entry, its first byte-identical entry in physical order.</summary>
public sealed record CompactLayout(string DirectoryKey, int[] Sources);

/// <summary>Stages a compact XDVDFS filesystem within the original SVOD block count.</summary>
public sealed class XdvdfsRepack
{
    private readonly Xdvdfs _disc;
    private readonly XdvdfsEntry[] _entries;
    private readonly Dictionary<XdvdfsEntry, XdvdfsEntry> _duplicates = [];
    private readonly XdvdfsEntry _root;
    private readonly uint _firstSector;
    private readonly GodPackage _package;
    private readonly XdvdfsEntry _target;

    public CompactLayout Layout { get; }
    public bool ReusedLayout { get; }
    public long Capacity { get; }
    public long LogicalOffset => _package.VolumeToLogical((long)_firstSector * Xdvdfs.SectorSize);

    public XdvdfsRepack(GodPackage package, Xdvdfs disc, XdvdfsEntry target, CompactLayout? previous = null)
    {
        _package = package;
        _disc = disc;
        _target = target;
        _root = new XdvdfsEntry("", disc.RootSector, disc.RootSize, 0x10);
        _entries = disc.Enumerate().Append(_root).Where(entry => entry.Size > 0)
            .OrderBy(entry => entry.StartSector).ToArray();
        _firstSector = _entries[0].StartSector;

        // Only accept a layout from the last validated compacted install. The directory
        // key also prevents reusing an index after a change in source ordering or format.
        string key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, Target = target.Path, Entries = _entries
        })));
        bool ValidSources(int[]? sources)
        {
            if (sources?.Length != _entries.Length) return false;
            for (int i = 0; i < sources.Length; i++)
            {
                int source = sources[i];
                if (source == i) continue;
                if (source < 0 || source >= i || sources[source] != source ||
                    !CanShare(_entries[source]) || !CanShare(_entries[i]) ||
                    _entries[i].Size != _entries[source].Size) return false;
            }
            return true;
        }

        if (previous?.DirectoryKey == key && ValidSources(previous.Sources))
        {
            Layout = previous;
            ReusedLayout = true;
        }
        else
        {
            var sources = Enumerable.Range(0, _entries.Length).ToArray();
            foreach (var group in sources.Where(i => CanShare(_entries[i])).GroupBy(i => _entries[i].Size))
            {
                if (group.Count() < 2) continue;
                var seen = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (int i in group)
                {
                    using var data = disc.OpenFile(_entries[i]);
                    string hash = Convert.ToHexString(SHA256.HashData(data));
                    if (seen.TryGetValue(hash, out int first)) sources[i] = first;
                    else seen.Add(hash, i);
                }
            }
            Layout = new(key, sources);
        }
        for (int i = 0; i < _entries.Length; i++)
            if (Layout.Sources[i] != i) _duplicates.Add(_entries[i], _entries[Layout.Sources[i]]);

        bool CanShare(XdvdfsEntry entry) => !entry.IsDirectory && entry != target;

        long occupied = _entries.Where(e => e != _target && !_duplicates.ContainsKey(e))
            .Sum(e => Align(e.Size));
        Capacity = (long)package.DataBlockCount * GodPackage.BlockSize - LogicalOffset - occupied;
        if (LogicalOffset < Xdvdfs.SectorSize || Capacity < Align(_target.Size))
            throw new NotSupportedException("The disc layout cannot be compacted within its declared size.");
    }

    public byte[] Stage(Stream destination, Stream replacement) =>
        Stage(destination, replacement, out _, reusePrefix: false);

    /// <summary>Stage only the suffix that can move when the target grows or shrinks.
    /// The skipped prefix is still part of the installed range for future restores.</summary>
    public byte[] Stage(Stream destination, Stream replacement, out long retainedBytes, bool reusePrefix)
    {
        if (Align(replacement.Length) > Capacity)
            throw new NotSupportedException($"The rebuilt archive exceeds the compacted disc budget of {Capacity:N0} bytes.");

        var sectors = new Dictionary<XdvdfsEntry, uint>();
        var directoryRecords = _entries.Where(entry => entry != _root).ToLookup(
            entry => entry.Path[..entry.Path.LastIndexOf('/')]);
        long offset = 0;
        foreach (var entry in _entries)
        {
            if (_duplicates.TryGetValue(entry, out var source))
            {
                sectors[entry] = sectors[source];
                continue;
            }
            sectors[entry] = checked(_firstSector + (uint)(offset / Xdvdfs.SectorSize));
            offset += Align(entry == _target ? replacement.Length : entry.Size);
        }

        uint firstWrite = _firstSector;
        if (reusePrefix && ReusedLayout)
        {
            // A directory before the target can still reference a file after it.
            // Start at the earliest such directory, or at the target itself.
            firstWrite = sectors[_target];
            foreach (var dir in _entries.Where(e => e.IsDirectory))
                if (sectors[dir] < firstWrite && directoryRecords[dir.Path].Any(c => sectors[c] >= sectors[_target]))
                    firstWrite = sectors[dir];
        }
        retainedBytes = (long)(firstWrite - _firstSector) * Xdvdfs.SectorSize;
        destination.SetLength(0);
        foreach (var entry in _entries)
        {
            if (_duplicates.ContainsKey(entry) || sectors[entry] < firstWrite) continue;
            destination.Position = (long)(sectors[entry] - firstWrite) * Xdvdfs.SectorSize;
            if (entry == _target)
            {
                replacement.Position = 0;
                replacement.CopyTo(destination, 1 << 20);
            }
            else if (entry.IsDirectory)
            {
                var records = new byte[entry.Size];
                long originalOffset = (long)entry.StartSector * Xdvdfs.SectorSize;
                _package.Read(originalOffset, records);
                foreach (var child in directoryRecords[entry.Path])
                {
                    int record = checked((int)(child.RecordOffset - originalOffset));
                    BinaryPrimitives.WriteUInt32LittleEndian(records.AsSpan(record + 4), sectors[child]);
                    if (child == _target)
                        BinaryPrimitives.WriteUInt32LittleEndian(records.AsSpan(record + 8), (uint)replacement.Length);
                }
                destination.Write(records);
            }
            else
            {
                using var file = _disc.OpenFile(entry);
                file.CopyTo(destination, 1 << 20);
            }
        }

        var rootSector = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(rootSector, sectors[_root]);
        return rootSector;
    }

    private static long Align(long bytes) =>
        (bytes + Xdvdfs.SectorSize - 1) / Xdvdfs.SectorSize * Xdvdfs.SectorSize;
}
