using System.Diagnostics;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;

namespace Gladius.Cli;

/// <summary>
/// gmm - Gladius Mod Manager command-line tool. Only install/restore write to game files.
/// </summary>
public static class Program
{
    private const string Usage = """
        gmm - Gladius Mod Manager

        Sources (<src>): path to a GOD package header (...\Content\Game\DefaultPackage),
                         an XISO / full disc image, or (for bec-* commands) a gladius.bec file.

          gmm info <src>                        package / disc summary
          gmm disc-ls <src>                     list files on the Xbox disc
          gmm disc-extract <src> <out> [filter] extract disc files (substring filter)
          gmm disc-hash <src>                   SHA-256, size and path of every disc file (diff two images)
          gmm bec-ls <src> [--names <file>]     list BEC entries (names resolved where known)
          gmm bec-extract <src> <out> [--names <file>]
          gmm bec-verify <src>                  decompress every entry and check sizes
          gmm hash <path>...                    print the BEC hash of archive paths
          gmm god-verify <pkg>                  check the package's SVOD hash tree

          Mod list (stored per user; --profile <file> uses another list):
        """ + "\n" + ModsCommand.Usage + "\n" + """

          Installing (writes to the installed package; originals are backed up first):
          gmm install <pkg> [--backup <dir>]    restore originals, then apply the enabled mods in load order
          gmm install <pkg> <mod-dir>...        same, with exactly these mods instead of the mod list
          gmm restore <pkg> [--backup <dir>]    put the original files back
          gmm launch                            start Gladius through the Xbox app

          Native code mods ([[xbe_patch]] edits to default.xbe; install applies these automatically):
          gmm emu-patch <pkg>                   one-time: bypass the emulator's XBE section-digest
                                                check so edited code runs (install does this for you)
          gmm emu-unpatch <pkg>                 undo the emulator patch (restore also does this)

          Expanded disc image for xemu (reads <src> only; no GOD size limit):
          gmm build-xiso <src> <out.iso>        the enabled mods from the mod list
          gmm build-xiso <src> <out.iso> <mod-dir>...   exactly these mods
          gmm build-xiso <src> <out.iso> --no-mods      an unmodified XISO
          --compact                             rebuild gladius.bec tightly (slower) instead of appending changes
                                                <src> must be unmodified: an original package or XISO
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }
        try
        {
            return args[0] switch
            {
                "info" => Info(args[1]),
                "disc-ls" => DiscList(args[1]),
                "disc-extract" => DiscExtract(args[1], args[2], args.Length > 3 ? args[3] : null),
                "disc-hash" => DiscHash(args[1]),
                "bec-ls" => BecList(args[1], NamesArg(args)),
                "bec-extract" => BecExtract(args[1], args[2], NamesArg(args)),
                "bec-verify" => BecVerify(args[1]),
                "hash" => Hash(args.Skip(1)),
                "god-verify" => GodVerify(args[1]),
                "install" => Install.Run(args[1],
                    ModsCommand.InstallList(Positional(args, 2, required: false), Option(args, "--profile")),
                    Option(args, "--backup"),
                    ModsCommand.DisabledRows(Positional(args, 2, required: false), Option(args, "--profile"))),
                "mods" => ModsCommand.Run(WithoutOptions(args, 1, "--profile", "--backup"),
                    Option(args, "--profile"), Option(args, "--backup")),
                "status" => ModsCommand.Status(Option(args, "--profile"), Option(args, "--backup")),
                "restore" => Install.Restore(args[1], Option(args, "--backup")),
                "launch" => Install.Launch(),
                "poke" => Poke.Run(args[1], args[2], args.Skip(3).ToArray()),
                "unpoke" => Poke.Unpoke(args[1]),
                "emu-patch" => EmuDigestPatch.RunApply(args[1]),
                "emu-unpatch" => EmuDigestPatch.RunRemove(args[1]),
                "build-xiso" => BuildXiso.Run(args[1], args[2], args.Contains("--no-mods")
                    ? []
                    : ModsCommand.InstallList(Positional(args.Where(a => a is not ("--no-mods" or "--compact")).ToArray(), 3, required: false),
                                              Option(args, "--profile")),
                    compact: args.Contains("--compact")),
                _ => Fail($"Unknown command '{args[0]}'.\n\n{Usage}"),
            };
        }
        catch (IndexOutOfRangeException)
        {
            return Fail($"Missing arguments.\n\n{Usage}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                                       or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail(ex.Message);
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static string? NamesArg(string[] args)
    {
        int i = Array.IndexOf(args, "--names");
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];
        var bundled = Path.Combine(AppContext.BaseDirectory, "known-paths.txt");
        return File.Exists(bundled) ? bundled : null;
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>Arguments from <paramref name="start"/>, minus the named options and their values.</summary>
    private static List<string> WithoutOptions(string[] args, int start, params string[] names)
    {
        var result = new List<string>();
        for (int i = start; i < args.Length; i++)
        {
            if (names.Contains(args[i])) { i++; continue; }
            result.Add(args[i]);
        }
        return result;
    }

    /// <summary>Arguments from <paramref name="start"/> that are not options or option values.</summary>
    private static List<string> Positional(string[] args, int start, bool required = true)
    {
        var result = new List<string>();
        for (int i = start; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal)) { i++; continue; }
            result.Add(args[i]);
        }
        if (result.Count == 0 && required) throw new IndexOutOfRangeException();
        return result;
    }

    private static int GodVerify(string src)
    {
        var sw = Stopwatch.StartNew();
        var problems = SvodHashTree.Verify(Path.GetFullPath(src));
        foreach (var p in problems.Take(50)) Console.WriteLine(p);
        Console.WriteLine(problems.Count == 0
            ? $"SVOD hash tree consistent ({sw.Elapsed.TotalSeconds:F1}s)"
            : $"{problems.Count} problems (expected while mods are installed: 'gmm install' leaves the " +
              "hash tree as shipped; 'gmm restore' puts the originals back)");
        return problems.Count == 0 ? 0 : 2;
    }

    internal static IXdvdfsSource OpenDisc(string src)
    {
        if (Directory.Exists(src + ".data")) return GodPackage.Open(src);
        return XisoImage.Open(src);
    }

    private static BecArchive OpenBec(string src, out IDisposable? owner)
    {
        owner = null;
        if (src.EndsWith(".bec", StringComparison.OrdinalIgnoreCase)) return BecArchive.Open(src);
        var disc = OpenDisc(src);
        owner = disc;
        var fs = new Xdvdfs(disc);
        var entry = fs.Find("gladius.bec") ?? throw new FileNotFoundException("gladius.bec not found on disc.");
        return BecArchive.Open(fs.OpenFile(entry), ownsStream: true);
    }

    private static int Info(string src)
    {
        using var disc = OpenDisc(src);
        if (disc is GodPackage g)
        {
            Console.WriteLine($"Container      : {g.Magic} (GOD / SVOD)");
            Console.WriteLine($"Signature hex  : {Convert.ToHexString(g.Signature.Span)}");
            Console.WriteLine($"Display name   : {g.DisplayName}");
            Console.WriteLine($"Title ID       : {g.TitleId:X8}");
            Console.WriteLine($"Content type   : 0x{g.ContentType:X8}{(g.ContentType == 0x5000 ? " (Xbox Original)" : "")}");
            Console.WriteLine($"Data files     : {g.DataFileCount}");
            Console.WriteLine($"Data blocks    : {g.DataBlockCount} (start block 0x{g.StartDataBlock:X})");
            Console.WriteLine($"Enhanced GDF   : {g.EnhancedGdfLayout}");
        }
        else if (disc is XisoImage x)
        {
            Console.WriteLine($"Container      : XDVDFS image (partition base 0x{x.PartitionBase:X})");
        }
        var fs = new Xdvdfs(disc);
        var files = fs.Enumerate().Where(e => !e.IsDirectory).ToList();
        Console.WriteLine($"Disc root      : sector {fs.RootSector}, {files.Count} files, {files.Sum(f => (long)f.Size):N0} bytes");
        return 0;
    }

    private static int DiscList(string src)
    {
        using var disc = OpenDisc(src);
        foreach (var e in new Xdvdfs(disc).Enumerate())
            Console.WriteLine($"{(e.IsDirectory ? 'D' : 'F')} {e.Size,11} {e.StartSector,8} {e.Path}");
        return 0;
    }

    private static int DiscExtract(string src, string outDir, string? filter)
    {
        using var disc = OpenDisc(src);
        var fs = new Xdvdfs(disc);
        foreach (var e in fs.Enumerate())
        {
            if (e.IsDirectory) continue;
            if (filter != null && !e.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var dst = SafeCombine(outDir, e.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            using var input = fs.OpenFile(e);
            using var output = File.Create(dst);
            input.CopyTo(output, 1 << 20);
            Console.WriteLine($"extracted {e.Path}");
        }
        return 0;
    }

    /// <summary>One line per file, sorted by path, so two discs can be compared with a text diff.</summary>
    private static int DiscHash(string src)
    {
        using var disc = OpenDisc(src);
        var fs = new Xdvdfs(disc);
        foreach (var e in fs.Enumerate().Where(e => !e.IsDirectory).OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase))
        {
            using var s = fs.OpenFile(e);
            Console.WriteLine($"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s))} {e.Size,11} {e.Path}");
        }
        return 0;
    }

    private static int BecList(string src, string? namesFile)
    {
        var names = namesFile != null ? BecHash.LoadKnownPaths(namesFile) : [];
        using var bec = OpenBec(src, out var owner);
        using (owner)
        {
            Console.WriteLine($"# BEC v{bec.Version}, alignment 0x{bec.Alignment:X}, {bec.Entries.Count} entries, " +
                              $"{bec.Entries.Count(e => names.ContainsKey(e.Hash))} named");
            foreach (var e in bec.Entries)
            {
                names.TryGetValue(e.Hash, out var name);
                Console.WriteLine($"{e.Hash:x8} {e.Offset:x8} {e.StoredSize,9} {e.Size,9} f{e.Flags:x2} {name}");
            }
        }
        return 0;
    }

    private static int BecExtract(string src, string outDir, string? namesFile)
    {
        var names = namesFile != null ? BecHash.LoadKnownPaths(namesFile) : [];
        using var bec = OpenBec(src, out var owner);
        using (owner)
        {
            int n = 0;
            foreach (var e in bec.Entries)
            {
                var data = bec.Read(e);
                string rel = names.TryGetValue(e.Hash, out var name)
                    ? name
                    : $"_unnamed/{e.Hash:x8}{PayloadKind.GuessExtension(data)}";
                var dst = SafeCombine(outDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.WriteAllBytes(dst, data);
                if (++n % 2000 == 0) Console.WriteLine($"{n}/{bec.Entries.Count}");
            }
            Console.WriteLine($"extracted {n} entries to {outDir}");
        }
        return 0;
    }

    private static int BecVerify(string src)
    {
        var sw = Stopwatch.StartNew();
        using var bec = OpenBec(src, out var owner);
        using (owner)
        {
            int ok = 0, raw = 0, empty = 0, bad = 0;
            foreach (var e in bec.Entries)
            {
                try
                {
                    var data = bec.Read(e);
                    if (data.Length != e.Size) { bad++; continue; }
                    if (e.Size == 0) empty++;
                    else if (!e.IsCompressed) raw++;
                    else ok++;
                }
                catch (InvalidDataException ex)
                {
                    bad++;
                    Console.Error.WriteLine($"{e.Hash:x8}: {ex.Message}");
                }
            }
            Console.WriteLine($"compressed ok {ok}, stored raw {raw}, empty {empty}, failed {bad} " +
                              $"({bec.Entries.Count} entries, {sw.Elapsed.TotalSeconds:F1}s)");
            return bad == 0 ? 0 : 2;
        }
    }

    private static int Hash(IEnumerable<string> paths)
    {
        foreach (var p in paths) Console.WriteLine($"{BecHash.Compute(p):x8} {BecHash.Normalize(p)}");
        return 0;
    }

    /// <summary>Combines an archive-internal path with an output root, refusing to escape it.</summary>
    private static string SafeCombine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.TrimStart('/', '\\')));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Refusing to write outside output directory: {relative}");
        return full;
    }
}
