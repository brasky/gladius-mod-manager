using System.Globalization;
using System.Text;
using Gladius.Cli;
using Gladius.Formats.Containers;

namespace Gladius.Research;

/// <summary>
/// Experiment: patch raw bytes of a file inside the package (e.g. <c>default.xbe</c>) as a data-block
/// write, to test whether the Microsoft emulator boots and runs a modified executable. This is NOT a
/// mod: it keeps its own backup under <c>%LOCALAPPDATA%\GladiusModManager\poke\&lt;title&gt;</c> so
/// <c>gmm-research unpoke</c> reverts exactly this change, leaving any installed mods in place. See
/// docs/research/platform-and-formats.md section 7 (data blocks are not hash-checked).
/// </summary>
internal static class Poke
{
    public const string Usage = """
          gmm-research poke <pkg> <xdvdfs-path> <file-offset-hex> (str:<text>|hex:<bytes>) [<offset> <repl> ...]
          gmm-research unpoke <pkg>                      undo the last poke (restores the saved data files)
        """;

    private static string PokeDir(uint titleId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GladiusModManager", "poke", titleId.ToString("X8"));

    public static int Run(string package, string xdvdfsPath, IReadOnlyList<string> offsetsAndBytes)
    {
        package = Path.GetFullPath(package);
        if (offsetsAndBytes.Count == 0 || offsetsAndBytes.Count % 2 != 0)
            throw new InvalidOperationException($"Usage:\n{Usage}");
        var patches = new List<(long Offset, byte[] Bytes)>();
        for (int i = 0; i < offsetsAndBytes.Count; i += 2)
        {
            long off = long.Parse(offsetsAndBytes[i].Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            string r = offsetsAndBytes[i + 1];
            byte[] bytes = r.StartsWith("str:", StringComparison.Ordinal) ? Encoding.Latin1.GetBytes(r[4..])
                : r.StartsWith("hex:", StringComparison.Ordinal) ? Convert.FromHexString(r[4..].Replace(" ", ""))
                : throw new InvalidOperationException("Replacement must start with str: or hex:.");
            patches.Add((off, bytes));
        }
        Install.EnsureNotRunning();

        uint titleId;
        var writes = new List<(long Logical, byte[] Bytes)>();
        using (var pkg = GodPackage.Open(package))
        {
            titleId = pkg.TitleId;
            var fs = new Xdvdfs(pkg);
            var entry = fs.Find(xdvdfsPath) ?? throw new FileNotFoundException($"{xdvdfsPath} is not on the disc.");
            long fileLogical = pkg.VolumeToLogical((long)entry.StartSector * Xdvdfs.SectorSize);
            using var stream = fs.OpenFile(entry);
            foreach (var (fileOffset, bytes) in patches)
            {
                if (fileOffset + bytes.Length > entry.Size)
                    throw new InvalidOperationException($"Offset {fileOffset:x}+{bytes.Length} is past the end of {xdvdfsPath} ({entry.Size} bytes).");
                var original = new byte[bytes.Length];
                stream.Position = fileOffset;
                stream.ReadExactly(original);
                Console.WriteLine($"{xdvdfsPath} +0x{fileOffset:x}: {Show(original)} -> {Show(bytes)}");
                writes.Add((fileLogical + fileOffset, bytes));
            }
        }

        var affected = GodPackageWriter.AffectedFiles(package, writes.Select(w => (w.Logical, w.Bytes.Length)));
        var pokeDir = PokeDir(titleId);
        if (Directory.Exists(pokeDir))
            throw new InvalidOperationException($"A poke is already in place ({pokeDir}). Run 'gmm-research unpoke {package}' first.");
        var root = Path.GetDirectoryName(package)!;
        Directory.CreateDirectory(pokeDir);
        foreach (var rel in affected)
        {
            var dst = Path.Combine(pokeDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(root, rel), dst);
            Console.WriteLine($"  saved {rel}");
        }

        using (var writer = GodPackageWriter.Open(package))
            foreach (var (logical, bytes) in writes) writer.WriteLogical(logical, bytes);

        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            var entry = fs.Find(xdvdfsPath)!;
            using var stream = fs.OpenFile(entry);
            for (int i = 0; i < patches.Count; i++)
            {
                stream.Position = patches[i].Offset;
                var check = new byte[patches[i].Bytes.Length];
                stream.ReadExactly(check);
                if (!check.AsSpan().SequenceEqual(patches[i].Bytes)) throw new InvalidDataException("Read-back does not match.");
            }
        }
        Console.WriteLine($"Poked {patches.Count} location(s). Read-back OK. Launch and check. Undo with 'gmm-research unpoke {package}'.");
        return 0;
    }

    public static int Unpoke(string package)
    {
        package = Path.GetFullPath(package);
        uint titleId;
        using (var g = GodPackage.Open(package)) titleId = g.TitleId;
        var pokeDir = PokeDir(titleId);
        if (!Directory.Exists(pokeDir)) { Console.WriteLine("No poke to undo."); return 0; }
        Install.EnsureNotRunning();
        var root = Path.GetDirectoryName(package)!;
        foreach (var src in Directory.GetFiles(pokeDir, "Data????", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(pokeDir, src);
            File.Copy(src, Path.Combine(root, rel), overwrite: true);
            Console.WriteLine($"  restored {rel}");
        }
        Directory.Delete(pokeDir, recursive: true);
        Console.WriteLine("Unpoked.");
        return 0;
    }

    private static string Show(byte[] b) =>
        $"\"{new string(b.Select(c => c is >= 0x20 and < 0x7f ? (char)c : '.').ToArray())}\" ({Convert.ToHexString(b)})";
}
