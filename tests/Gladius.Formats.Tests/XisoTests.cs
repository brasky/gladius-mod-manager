using System.Buffers.Binary;
using System.Text;
using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

public sealed class XdvdfsDirectoryTests
{
    private static XdvdfsRecord File(string name, uint sector = 100, uint size = 1) =>
        new(name, sector, size, XdvdfsDirectory.FileAttribute);

    /// <summary>Record name at a byte offset of an encoded directory.</summary>
    private static string NameAt(byte[] dir, int offset) => Encoding.ASCII.GetString(dir, offset + 14, dir[offset + 13]);

    /// <summary>Binary search from the root record, independent of the encoder's comparer.</summary>
    internal static int? Search(byte[] dir, string name)
    {
        int offset = 0;
        while (true)
        {
            int cmp = string.CompareOrdinal(name.ToUpperInvariant(), NameAt(dir, offset).ToUpperInvariant());
            if (cmp == 0) return offset;
            int next = BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(offset + (cmp < 0 ? 0 : 2))) * 4;
            if (next == 0) return null;
            offset = next;
        }
    }

    [Fact]
    public void Root_is_the_lower_middle_and_records_are_in_preorder()
    {
        var dir = XdvdfsDirectory.Encode([File("D"), File("b"), File("C"), File("a")]);
        // Sorted a b C D: root = lower middle (b), then its left subtree (a), then right (C, whose right is D).
        Assert.Equal(["b", "a", "C", "D"], [NameAt(dir, 0), NameAt(dir, 16), NameAt(dir, 32), NameAt(dir, 48)]);
        Assert.Equal(16 / 4, BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(0)));
        Assert.Equal(32 / 4, BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(2)));
        Assert.Equal(48 / 4, BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(34)));
        Assert.Equal(0xFF, dir[15]);         // record tail padding
        Assert.Equal(0xFF, dir[64]);         // sector tail padding
        Assert.Equal(Xdvdfs.SectorSize, dir.Length);
    }

    [Fact]
    public void Names_sort_with_letters_uppercased()
    {
        // Uppercased, '_' (0x5F) sorts after 'B' (0x42); with lowercase comparison it would sort before 'b'.
        Assert.True(XdvdfsDirectory.CompareNames("ab", "A_B") < 0);
        Assert.True(XdvdfsDirectory.CompareNames("A", "ab") < 0);
        Assert.Equal(0, XdvdfsDirectory.CompareNames("Data", "DATA"));
    }

    [Fact]
    public void Large_directories_span_sectors_without_splitting_records_and_stay_searchable()
    {
        var names = Enumerable.Range(0, 400).Select(i => $"{(char)('a' + i % 26)}_{i:D3}_{new string('X', i % 40)}.Tok").ToList();
        var dir = XdvdfsDirectory.Encode(names.Select(n => File(n)).ToList());

        Assert.True(dir.Length > 4 * Xdvdfs.SectorSize);
        Assert.Equal(0, dir.Length % Xdvdfs.SectorSize);
        foreach (var name in names)
        {
            int? at = Search(dir, name.ToLowerInvariant());
            Assert.NotNull(at);
            int end = at!.Value + 14 + name.Length - 1;
            Assert.Equal(at.Value / Xdvdfs.SectorSize, end / Xdvdfs.SectorSize);
        }
        Assert.Null(Search(dir, "missing"));
    }

    [Fact]
    public void Refuses_what_the_original_disc_never_contains()
    {
        Assert.Throws<NotSupportedException>(() => XdvdfsDirectory.Encode([]));
        Assert.Throws<ArgumentException>(() => XdvdfsDirectory.Encode([File("a.txt"), File("A.TXT")]));
        Assert.Throws<ArgumentException>(() => XdvdfsDirectory.Encode([File("a/b")]));
        Assert.Throws<ArgumentException>(() => XdvdfsDirectory.Encode([File("é")]));
        Assert.Throws<ArgumentException>(() => XdvdfsDirectory.Encode([File(new string('a', 256))]));
    }

    [Fact]
    public void Refuses_directories_beyond_the_u16_link_range()
    {
        var names = Enumerable.Range(0, 1200).Select(i => $"{i:D6}{new string('n', 220)}").ToList();
        Assert.Throws<NotSupportedException>(() => XdvdfsDirectory.Encode(names.Select(n => File(n)).ToList()));
    }
}

public sealed class XisoBuilderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gmm-xiso-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Content(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void Add(XisoBuilder builder, string path, byte[] data) =>
        builder.SetFile(path, data.Length, () => new MemoryStream(data));

    private string Write(XisoBuilder builder, string name)
    {
        string path = Path.Combine(_dir, name);
        using var fs = System.IO.File.Create(path);
        long written = builder.Write(fs);
        Assert.Equal(fs.Length, written);
        return path;
    }

    private static Dictionary<string, byte[]> ReadAll(Xdvdfs fs) =>
        fs.Enumerate().Where(e => !e.IsDirectory).ToDictionary(e => e.Path, e =>
        {
            using var s = fs.OpenFile(e);
            var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        });

    /// <summary>Resolves a path by binary search through each directory, the way a lookup by name works.</summary>
    private static XdvdfsRecord? Lookup(IXdvdfsSource source, Xdvdfs fs, string path)
    {
        uint sector = fs.RootSector, size = fs.RootSize;
        XdvdfsRecord? found = null;
        foreach (var part in path.Split('/'))
        {
            var dir = new byte[size];
            source.Read((long)sector * Xdvdfs.SectorSize, dir);
            int? at = XdvdfsDirectoryTests.Search(dir, part);
            if (at == null) return null;
            sector = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(at.Value + 4));
            size = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(at.Value + 8));
            found = new XdvdfsRecord(part, sector, size, dir[at.Value + 12]);
        }
        return found;
    }

    private static readonly (string Path, byte[] Data)[] Sample =
    [
        ("default.xbe", Content(5000, 1)),
        ("gladius.bec", Content(0x800, 2)),
        ("data/movies/01S.sfd", Content(1, 3)),
        ("data/Audio/XBOX/Arena/A_B.XSB", Content(0x1801, 4)),
        ("data/Audio/XBOX/Arena/AB.xsb", Content(300, 5)),
    ];

    private string BuildSample()
    {
        var builder = new XisoBuilder { FileTime = 0x01C3822_41D16C190 };
        foreach (var (path, data) in Sample) Add(builder, path, data);
        return Write(builder, "sample.iso");
    }

    [Fact]
    public void Image_round_trips_through_the_xiso_reader_and_tree_lookup()
    {
        string iso = BuildSample();
        var raw = System.IO.File.ReadAllBytes(iso);
        Assert.Equal(0, raw.Length % Xdvdfs.SectorSize);
        Assert.All(raw[..0x10000], b => Assert.Equal(0, b));
        Assert.Equal(Xdvdfs.Magic.ToArray(), raw[0x10000..0x10014]);
        Assert.Equal(Xdvdfs.Magic.ToArray(), raw[(0x10000 + 0x7EC)..(0x10000 + 0x800)]);

        using var image = XisoImage.Open(iso);
        Assert.Equal(0, image.PartitionBase);
        var fs = new Xdvdfs(image);
        Assert.Equal(0x01C382241D16C190, fs.FileTime);
        var files = ReadAll(fs);
        Assert.Equal(Sample.Length, files.Count);
        foreach (var (path, data) in Sample)
        {
            Assert.Equal(data, files["/" + path]);
            var record = Lookup(image, fs, path.ToUpperInvariant());
            Assert.NotNull(record);
            Assert.Equal((uint)data.Length, record!.Value.Size);
            Assert.Equal(XdvdfsDirectory.FileAttribute, record.Value.Attributes);
        }
        Assert.Equal(XdvdfsDirectory.DirectoryAttribute, Lookup(image, fs, "data/Audio")!.Value.Attributes);
    }

    [Fact]
    public void Rebuilding_without_changes_reproduces_the_image()
    {
        string first = BuildSample();
        using var image = XisoImage.Open(first);
        string second = Write(XisoBuilder.FromDisc(new Xdvdfs(image)), "copy.iso");
        Assert.Equal(System.IO.File.ReadAllBytes(first), System.IO.File.ReadAllBytes(second));
    }

    [Fact]
    public void Grown_files_keep_their_place_and_added_files_go_last()
    {
        using var image = XisoImage.Open(BuildSample());
        var source = new Xdvdfs(image);
        var builder = XisoBuilder.FromDisc(source);
        var bigger = Content(0x5000, 9);
        var added = Content(777, 10);
        Add(builder, "/GLADIUS.BEC", bigger);            // case-insensitive replace
        Add(builder, "data/new/extra.tok", added);
        Assert.True(builder.Remove("data/movies/01S.sfd"));
        Assert.True(builder.Remove("data/movies"));      // would be empty otherwise
        Assert.False(builder.Remove("nope"));

        using var rebuilt = XisoImage.Open(Write(builder, "modded.iso"));
        var fs = new Xdvdfs(rebuilt);
        var files = ReadAll(fs);
        Assert.Equal(bigger, files["/gladius.bec"]);
        Assert.Equal(added, files["/data/new/extra.tok"]);
        Assert.False(files.ContainsKey("/data/movies/01S.sfd"));
        foreach (var (path, data) in Sample.Where(s => s.Path is not ("gladius.bec" or "data/movies/01S.sfd")))
            Assert.Equal(data, files["/" + path]);

        var order = fs.Enumerate().OrderBy(e => e.StartSector).Select(e => e.Path).ToList();
        var originalOrder = source.Enumerate().OrderBy(e => e.StartSector).Select(e => e.Path)
            .Where(order.Contains).ToList();
        Assert.Equal(originalOrder, order.Where(originalOrder.Contains).ToList());
        Assert.Equal(["/data/new", "/data/new/extra.tok"], order.TakeLast(2));
    }

    [Fact]
    public void Refuses_unverified_or_impossible_contents()
    {
        var builder = new XisoBuilder();
        Assert.Throws<NotSupportedException>(() => builder.SetFile("empty.txt", 0, () => Stream.Null));
        Assert.Throws<NotSupportedException>(() => builder.SetFile("huge.bin", 1L << 32, () => Stream.Null));
        Assert.Throws<ArgumentException>(() => builder.SetFile("bad|name?é", 1, () => Stream.Null));
        Add(builder, "a/file", [1]);
        Assert.Throws<InvalidOperationException>(() => Add(builder, "a", [1]));
        Assert.Throws<InvalidOperationException>(() => Add(builder, "a/file/x", [1]));

        builder.SetFile("short.bin", 10, () => new MemoryStream(new byte[3]));
        Assert.Throws<EndOfStreamException>(() => builder.Write(Stream.Null));
    }
}

public sealed class XbeHeaderTests
{
    [Fact]
    public void Reads_the_certificate_title_id()
    {
        var xbe = new byte[0x200];
        "XBEH"u8.CopyTo(xbe);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x104), 0x10000);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x118), 0x10180);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x188), 0x4C410008);
        Assert.Equal(0x4C410008u, XbeHeader.ReadTitleId(new MemoryStream(xbe)));
        xbe[0] = (byte)'Y';
        Assert.Throws<InvalidDataException>(() => XbeHeader.ReadTitleId(new MemoryStream(xbe)));
    }
}
