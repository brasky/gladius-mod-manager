using System.Buffers.Binary;

namespace Gladius.Formats.Containers;

/// <summary>
/// Builds a new XISO (plain XDVDFS image, the format xemu loads) with no size limit beyond the
/// format's own: u32 sector numbers and file sizes under 4 GiB.
/// </summary>
/// <remarks>
/// <para>Layout: 32 zero sectors, the volume descriptor at sector 32 (0x10000), then every directory
/// and file from sector 33 on, each starting on a sector boundary, with zero padding.</para>
/// <para>Items keep the order they had on the source disc, so a rebuild with no changes reproduces the
/// source's relative layout. A replaced file keeps its place even when it grows. Added files and
/// directories go after everything else, in the order they were added.</para>
/// <para>Directories are encoded by <see cref="XdvdfsDirectory"/>. Empty files and empty directories are
/// refused because the original disc has neither, so their encoding is unverified.</para>
/// </remarks>
public sealed class XisoBuilder
{
    public const uint DescriptorSector = 32;
    private const int CopyBuffer = 1 << 20;

    private sealed class Node
    {
        public required string Name { get; init; }
        public required bool IsDirectory { get; init; }
        public byte Attributes { get; set; }
        public long Length { get; set; }
        public Func<Stream>? Open { get; set; }
        public Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long Order { get; set; }
    }

    private readonly Node _root = new() { Name = "", IsDirectory = true, Attributes = XdvdfsDirectory.DirectoryAttribute };
    // Source sectors are u32, so these orders sort after every item taken from a disc.
    private long _nextOrder = 1L << 32;

    /// <summary>Written to the volume descriptor. <see cref="FromDisc"/> copies the source's value.</summary>
    public long FileTime { get; set; }

    /// <summary>Starts from every file and directory of an existing disc. Files are read from the
    /// source while <see cref="Write"/> runs, so keep it open until then.</summary>
    public static XisoBuilder FromDisc(Xdvdfs disc)
    {
        var builder = new XisoBuilder { FileTime = disc.FileTime };
        builder._root.Order = disc.RootSector;
        foreach (var entry in disc.Enumerate())
        {
            var (parentPath, name) = Split(entry.Path);
            var parent = builder.Directory(parentPath, create: false)
                         ?? throw new InvalidDataException($"Directory of {entry.Path} not found.");
            parent.Children.Add(name, new Node
            {
                Name = name,
                IsDirectory = entry.IsDirectory,
                Attributes = entry.Attributes,
                Length = entry.Size,
                Open = entry.IsDirectory ? null : () => disc.OpenFile(entry),
                Order = entry.StartSector,
            });
        }
        return builder;
    }

    /// <summary>Adds a file, or replaces an existing one in place. Missing directories are created.</summary>
    /// <param name="path">Disc path such as <c>gladius.bec</c> or <c>data/movies/new.sfd</c>.</param>
    /// <param name="open">Opens the contents; called once during <see cref="Write"/> and disposed after.</param>
    public void SetFile(string path, long length, Func<Stream> open)
    {
        if (length <= 0)
            throw new NotSupportedException($"{path}: empty files are not supported (none on the original disc; encoding unverified).");
        if (length > uint.MaxValue)
            throw new NotSupportedException($"{path}: {length:N0} bytes exceeds the XDVDFS 4 GiB file limit.");
        var (parentPath, name) = Split(path);
        XdvdfsDirectory.ValidateName(name);
        var parent = Directory(parentPath, create: true)!;
        if (parent.Children.TryGetValue(name, out var existing))
        {
            if (existing.IsDirectory) throw new InvalidOperationException($"{path} is a directory.");
            existing.Length = length;
            existing.Open = open;
            return;
        }
        parent.Children.Add(name, new Node
        {
            Name = name,
            IsDirectory = false,
            Attributes = XdvdfsDirectory.FileAttribute,
            Length = length,
            Open = open,
            Order = _nextOrder++,
        });
    }

    /// <summary>Removes a file or a whole directory. Returns false when nothing is at that path.</summary>
    public bool Remove(string path)
    {
        var (parentPath, name) = Split(path);
        return Directory(parentPath, create: false)?.Children.Remove(name) ?? false;
    }

    /// <summary>Paths and sizes of every file that <see cref="Write"/> would write, in disc order.</summary>
    public IReadOnlyList<(string Path, long Length)> Files() =>
        Flatten().Where(n => !n.Node.IsDirectory).Select(n => (n.Path, n.Node.Length)).ToList();

    /// <summary>Writes the image from the current position of <paramref name="destination"/>, front to
    /// back, so any writable stream works. Returns the number of bytes written.</summary>
    public long Write(Stream destination, IProgress<long>? progress = null)
    {
        var items = Flatten().OrderBy(n => n.Node.Order).ToList();

        // Directory sizes depend only on child names, so they can be known before sectors are.
        var sizes = items.ToDictionary(
            i => i.Node,
            i => i.Node.IsDirectory ? EncodeDirectory(i.Node, _ => 0).Length : i.Node.Length);
        var sectors = new Dictionary<Node, uint>();
        long next = DescriptorSector + 1;
        foreach (var (node, _) in items)
        {
            sectors[node] = next <= uint.MaxValue
                ? (uint)next
                : throw new NotSupportedException("Image exceeds the XDVDFS u32 sector limit.");
            next += (sizes[node] + Xdvdfs.SectorSize - 1) / Xdvdfs.SectorSize;
        }

        long written = 0;
        WriteZeros(destination, DescriptorSector * Xdvdfs.SectorSize);
        destination.Write(Descriptor(sectors[_root], (uint)sizes[_root]));
        written += (DescriptorSector + 1) * Xdvdfs.SectorSize;

        var buffer = new byte[CopyBuffer];
        foreach (var (node, path) in items)
        {
            long length;
            if (node.IsDirectory)
            {
                var bytes = EncodeDirectory(node, n => sectors[n]);
                destination.Write(bytes);
                length = bytes.Length;
            }
            else
            {
                using var input = node.Open!();
                length = node.Length;
                for (long left = length; left > 0;)
                {
                    int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (n == 0) throw new EndOfStreamException($"{path} ended before its declared {length:N0} bytes.");
                    destination.Write(buffer, 0, n);
                    left -= n;
                }
                long tail = -length & (Xdvdfs.SectorSize - 1);
                WriteZeros(destination, tail);
                length += tail;
            }
            written += length;
            progress?.Report(written);
        }
        return written;
    }

    private byte[] EncodeDirectory(Node directory, Func<Node, uint> sectorOf) =>
        XdvdfsDirectory.Encode(directory.Children.Values
            .Select(c => new XdvdfsRecord(c.Name, sectorOf(c),
                c.IsDirectory ? (uint)EncodeDirectory(c, _ => 0).Length : (uint)c.Length, c.Attributes))
            .ToList());

    private byte[] Descriptor(uint rootSector, uint rootSize)
    {
        var d = new byte[Xdvdfs.SectorSize];
        Xdvdfs.Magic.CopyTo(d);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(20), rootSector);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(24), rootSize);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(28), FileTime);
        Xdvdfs.Magic.CopyTo(d.AsSpan(0x7EC)); // the original descriptor repeats the magic at its end
        return d;
    }

    private List<(Node Node, string Path)> Flatten()
    {
        var result = new List<(Node, string)> { (_root, "") };
        var stack = new Stack<(Node, string)>();
        stack.Push((_root, ""));
        while (stack.Count > 0)
        {
            var (dir, path) = stack.Pop();
            foreach (var child in dir.Children.Values)
            {
                string childPath = $"{path}/{child.Name}";
                result.Add((child, childPath));
                if (child.IsDirectory) stack.Push((child, childPath));
            }
        }
        return result;
    }

    private Node? Directory(string path, bool create)
    {
        var node = _root;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!node.Children.TryGetValue(part, out var child))
            {
                if (!create) return null;
                XdvdfsDirectory.ValidateName(part);
                child = new Node
                {
                    Name = part,
                    IsDirectory = true,
                    Attributes = XdvdfsDirectory.DirectoryAttribute,
                    Order = _nextOrder++,
                };
                node.Children.Add(part, child);
            }
            else if (!child.IsDirectory)
            {
                throw new InvalidOperationException($"{part} in {path} is a file, not a directory.");
            }
            node = child;
        }
        return node;
    }

    private static (string Parent, string Name) Split(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        int slash = normalized.LastIndexOf('/');
        return slash < 0 ? ("", normalized) : (normalized[..slash], normalized[(slash + 1)..]);
    }

    private static void WriteZeros(Stream s, long count)
    {
        Span<byte> zeros = stackalloc byte[Xdvdfs.SectorSize];
        for (; count > 0; count -= zeros.Length) s.Write(zeros[..(int)Math.Min(zeros.Length, count)]);
    }
}
