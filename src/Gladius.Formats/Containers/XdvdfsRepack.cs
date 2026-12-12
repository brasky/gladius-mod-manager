using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Gladius.Formats.Containers;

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

    public long Capacity { get; }
    public long LogicalOffset => _package.VolumeToLogical((long)_firstSector * Xdvdfs.SectorSize);

    public XdvdfsRepack(GodPackage package, Xdvdfs disc, XdvdfsEntry target)
    {
        _package = package;
        _disc = disc;
        _target = target;
        _root = new XdvdfsEntry("", disc.RootSector, disc.RootSize, 0x10);
        _entries = disc.Enumerate().Append(_root).Where(entry => entry.Size > 0)
            .OrderBy(entry => entry.StartSector).ToArray();
        _firstSector = _entries[0].StartSector;

        foreach (var group in _entries.Where(e => !e.IsDirectory && e != target).GroupBy(e => e.Size))
        {
            if (group.Count() < 2) continue;
            var seen = new Dictionary<string, XdvdfsEntry>(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                using var data = disc.OpenFile(entry);
                string hash = Convert.ToHexString(SHA256.HashData(data));
                if (seen.TryGetValue(hash, out var first))
                    _duplicates.Add(entry, first);
                else
                    seen.Add(hash, entry);
            }
        }

        long occupied = _entries.Where(e => e != _target && !_duplicates.ContainsKey(e))
            .Sum(e => Align(e.Size));
        Capacity = (long)package.DataBlockCount * GodPackage.BlockSize - LogicalOffset - occupied;
        if (LogicalOffset < Xdvdfs.SectorSize || Capacity < Align(_target.Size))
            throw new NotSupportedException("The disc layout cannot be compacted within its declared size.");
    }

    public byte[] Stage(Stream destination, Stream replacement)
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

        destination.SetLength(0);
        foreach (var entry in _entries)
        {
            if (_duplicates.ContainsKey(entry)) continue;
            destination.Position = (long)(sectors[entry] - _firstSector) * Xdvdfs.SectorSize;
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
