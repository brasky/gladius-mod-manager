using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Containers;

public sealed record XdvdfsEntry(string Path, uint StartSector, uint Size, byte Attributes)
{
    public bool IsDirectory => (Attributes & 0x10) != 0;
    internal long RecordOffset { get; init; }
}

/// <summary>Original-Xbox disc filesystem (XDVDFS / "XISO") reader.</summary>
public sealed class Xdvdfs
{
    public const int SectorSize = 0x800;
    public static ReadOnlySpan<byte> Magic => "MICROSOFT*XBOX*MEDIA"u8;

    private readonly IXdvdfsSource _source;
    public uint RootSector { get; }
    public uint RootSize { get; }
    /// <summary>The volume descriptor's FILETIME (u64 at 0x1C).</summary>
    public long FileTime { get; }

    public Xdvdfs(IXdvdfsSource source)
    {
        _source = source;
        var desc = new byte[SectorSize];
        source.ReadVolumeDescriptor(desc);
        if (!desc.AsSpan(0, 20).SequenceEqual(Magic))
            throw new InvalidDataException("Bad XDVDFS volume descriptor.");
        RootSector = BinaryPrimitives.ReadUInt32LittleEndian(desc.AsSpan(20));
        RootSize = BinaryPrimitives.ReadUInt32LittleEndian(desc.AsSpan(24));
        FileTime = BinaryPrimitives.ReadInt64LittleEndian(desc.AsSpan(28));
    }

    public IXdvdfsSource Source => _source;

    /// <summary>Enumerates every entry depth-first; directory entries precede their children.</summary>
    public IEnumerable<XdvdfsEntry> Enumerate() => EnumerateDirectory(RootSector, RootSize, "");

    private IEnumerable<XdvdfsEntry> EnumerateDirectory(uint sector, uint size, string parent)
    {
        if (size == 0) yield break;
        var data = new byte[size];
        _source.Read((long)sector * SectorSize, data);

        // Entries form a binary tree; offsets are in DWORDs from the start of the directory.
        var ordered = new List<XdvdfsEntry>();
        var visited = new HashSet<int>();
        var stack = new Stack<(int Offset, bool Expanded)>();
        stack.Push((0, false));
        while (stack.Count > 0)
        {
            var (off, expanded) = stack.Pop();
            if (off + 14 > data.Length) continue;
            ushort left = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off));
            if (left == 0xFFFF) continue;
            ushort right = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off + 2));
            if (!expanded)
            {
                if (!visited.Add(off)) continue;
                // In-order traversal: left, self, right.
                if (right != 0) stack.Push((right * 4, false));
                stack.Push((off, true));
                if (left != 0) stack.Push((left * 4, false));
                continue;
            }
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4));
            uint fsize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 8));
            byte attr = data[off + 12];
            byte nameLen = data[off + 13];
            string name = Encoding.Latin1.GetString(data, off + 14, nameLen);
            ordered.Add(new XdvdfsEntry($"{parent}/{name}", start, fsize, attr)
            {
                RecordOffset = (long)sector * SectorSize + off,
            });
        }

        foreach (var e in ordered)
        {
            yield return e;
            if (e.IsDirectory)
            {
                foreach (var child in EnumerateDirectory(e.StartSector, e.Size, e.Path))
                    yield return child;
            }
        }
    }

    public XdvdfsEntry? Find(string path)
    {
        var want = "/" + path.Replace('\\', '/').TrimStart('/');
        return Enumerate().FirstOrDefault(e => string.Equals(e.Path, want, StringComparison.OrdinalIgnoreCase));
    }

    public Stream OpenFile(XdvdfsEntry entry)
    {
        if (entry.IsDirectory) throw new ArgumentException("Entry is a directory.", nameof(entry));
        return new XdvdfsFileStream(_source, (long)entry.StartSector * SectorSize, entry.Size);
    }
}

/// <summary>Read-only, seekable stream over one file inside an XDVDFS volume.</summary>
internal sealed class XdvdfsFileStream(IXdvdfsSource source, long start, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = value is >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long left = length - _position;
        if (left <= 0) return 0;
        int n = (int)Math.Min(buffer.Length, left);
        source.Read(start + _position, buffer[..n]);
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
