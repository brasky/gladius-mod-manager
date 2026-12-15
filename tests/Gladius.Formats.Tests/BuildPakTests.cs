using System.Text;
using Gladius.Build;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;
using Gladius.Formats.Paks;

namespace Gladius.Formats.Tests;

public sealed class BuildPakTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gmm-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static byte[] L(string s) => Encoding.Latin1.GetBytes(s);
    private static string S(byte[] b) => Encoding.Latin1.GetString(b);

    [Fact]
    public void Pak_round_trips_and_aligns_with_filler()
    {
        var entries = new List<PakEntry>
        {
            new("a.tok", L("abc"), 0x1352F0),
            new("bb.bin", [1, 2, 3, 4, 5], 0x1352F0),
            new("c", [], 0x1352F0),
        };
        var pak = PakArchive.Write(entries);
        Assert.Equal(0, pak.Length % 4);
        var back = PakArchive.Read(pak);
        Assert.Equal(entries.Select(e => (e.Name, S(e.Data), e.Tag)), back.Select(e => (e.Name, S(e.Data), e.Tag)));
        Assert.Equal(pak, PakArchive.Write(back));
        Assert.Contains((byte)0xAF, pak);
    }

    [Fact]
    public void Tokenizer_splits_on_whitespace_and_commas_and_skips_comments()
    {
        var lines = CompiledTok.Tokenize("// header\r\n\r\nSKILLRANGE: 1, \"Plus\"\r\nSKILLMULTIHITDATA: \"*,*\"\r\nX: \",\" // note\r\n");
        Assert.Equal([["SKILLRANGE:", "1", "\"Plus\""], ["SKILLMULTIHITDATA:", "\"*", "*\""], ["X:", "\"", "\""]], lines);
    }

    [Fact]
    public void Compiled_tables_round_trip_with_two_byte_indices()
    {
        var table = CompiledTok.ReadTables([], []);
        var stream = new List<int>();
        for (int i = 0; i < 300; i++) stream.Add(table.Intern([$"KEY{i % 7}:", i.ToString()]));
        stream.Add(table.Intern(["KEY0:", "0"]));
        Assert.True(table.LineCount > 128 && table.StringCount > 128);

        var (s, l) = table.WriteTables();
        var back = CompiledTok.ReadTables(s, l);
        var brf = CompiledTok.WriteStream(stream);
        var read = back.ReadStream(brf);
        Assert.Equal(stream, read);
        Assert.Equal(["KEY5:", "299"], back.Line(read[299]));
        Assert.Equal(read[0], read[300]);
    }

    [Fact]
    public void Line_diff_keeps_unchanged_lines_across_edits()
    {
        string[] a = ["A", "B", "C", "D", "E", "F"];
        string[] b = ["A", "X", "C", "D", "Y", "Z", "F"];
        Assert.Equal([0, -1, 2, 3, -1, -1, 5], LineDiff.Match(a, b));
        Assert.Equal([-1, -1], LineDiff.Match(["A"], ["X", "Y"]));
        Assert.Equal([0, 1], LineDiff.Match(["A", "B"], ["A", "B"]));
    }

    /// <summary>A miniature gamestartup.pak: a loose-copy entry plus compiled skills, where one shipped
    /// compiled line differs from the loose text (as seven do in the real game).</summary>
    private static Dictionary<string, byte[]> MiniGame()
    {
        const string skills = "// skills\r\nSKILLCREATE: \"A Skill\"\r\nSKILLLEVEL: 1\r\nSKILLPREREQ: \"Loose\"\r\n\r\nSKILLCREATE: \"B Skill\"\r\nSKILLLEVEL: 2\r\n";
        var table = CompiledTok.ReadTables([], []);
        var stream = new List<int>();
        foreach (var line in CompiledTok.Tokenize(skills.Replace("\"Loose\"", "\"Shipped\"")))
            stream.Add(table.Intern(line));
        var (s, l) = table.WriteTables();
        var pak = PakArchive.Write([
            new("items.tok", L("ITEM: 1\r\n"), 7),
            new("skills.tok.brf", CompiledTok.WriteStream(stream), 7),
            new("skills_lines.bin", l, 7),
            new("skills_strings.bin", s, 7),
        ]);
        return new()
        {
            ["data/config/items.tok"] = L("ITEM: 1\r\n"),
            ["data/config/skills.tok"] = L(skills),
            ["data/config/ui.txt"] = L("COLOR Menu 1\r\n"),
            ["data/buildpaks/gamestartup.pak"] = pak,
        };
    }

    private string MakeMod(string id, string patches)
    {
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(Path.Combine(dir, "patches"));
        File.WriteAllText(Path.Combine(dir, "mod.toml"), $"id = \"{id}\"\nname = \"{id}\"\nversion = \"1.0.0\"\n");
        File.WriteAllText(Path.Combine(dir, "patches", "p.toml"), patches);
        return dir;
    }

    private static List<string> CompiledSkills(byte[] pak)
    {
        var e = PakArchive.Read(pak).ToDictionary(x => x.Name, x => x.Data);
        var table = CompiledTok.ReadTables(e["skills_strings.bin"], e["skills_lines.bin"]);
        return table.ReadStream(e["skills.tok.brf"]).Select(i => string.Join(' ', table.Line(i))).ToList();
    }

    [Fact]
    public void Skill_edits_compile_into_the_pak_and_keep_shipped_lines()
    {
        var game = MiniGame();
        var mod = Mod.Load(MakeMod("m", """
            [[replace]]
            file = "data/config/skills.tok"
            find = "SKILLCREATE: \"B Skill\"\r\nSKILLLEVEL: 2\r\n"
            with = "SKILLCREATE: \"B Skill\"\r\nSKILLLEVEL: 2\r\nSKILLRANGE: 32, \"Square\"\r\n"
            """));
        var changed = ModBuilder.Apply([mod], p => game.GetValueOrDefault(p));

        Assert.Contains("data/buildpaks/gamestartup.pak", changed.Keys);
        Assert.Equal([
            "SKILLCREATE: \"A Skill\"", "SKILLLEVEL: 1", "SKILLPREREQ: \"Shipped\"",
            "SKILLCREATE: \"B Skill\"", "SKILLLEVEL: 2", "SKILLRANGE: 32 \"Square\"",
        ], CompiledSkills(changed["data/buildpaks/gamestartup.pak"]));
    }

    [Fact]
    public void Loose_copies_are_mirrored_into_the_pak_and_others_are_left_alone()
    {
        var game = MiniGame();
        var mod = Mod.Load(MakeMod("m", """
            [[replace]]
            file = "data/config/items.tok"
            find = "ITEM: 1"
            with = "ITEM: 2"

            [[replace]]
            file = "data/config/ui.txt"
            find = "Menu 1"
            with = "Menu 2"
            """));
        var changed = ModBuilder.Apply([mod], p => game.GetValueOrDefault(p));
        var pak = PakArchive.Read(changed["data/buildpaks/gamestartup.pak"]);
        Assert.Equal("ITEM: 2\r\n", S(pak.Single(e => e.Name == "items.tok").Data));
        Assert.Equal(game["data/buildpaks/gamestartup.pak"].Length, changed["data/buildpaks/gamestartup.pak"].Length);
        Assert.Equal(4, pak.Count);
    }

    [Fact]
    public void Edits_outside_the_paks_leave_them_unchanged()
    {
        var game = MiniGame();
        var mod = Mod.Load(MakeMod("m", """
            [[replace]]
            file = "data/config/ui.txt"
            find = "Menu 1"
            with = "Menu 2"
            """));
        var changed = ModBuilder.Apply([mod], p => game.GetValueOrDefault(p));
        Assert.Equal(["data/config/ui.txt"], changed.Keys);
    }

    [RealDiscFact]
    public void Real_gamestartup_pak_round_trips_and_matches_the_loose_skills()
    {
        using var package = GodPackage.Open(RealDiscFactAttribute.Package!);
        var fs = new Xdvdfs(package);
        using var bec = BecArchive.Open(fs.OpenFile(fs.Find("gladius.bec")!), ownsStream: true);
        byte[] Read(string p) => bec.TryGetEntry(p, out var e) ? bec.Read(e) : throw new FileNotFoundException(p);

        foreach (var name in new[] { "gamestartup", "sysinit", "fx_files" })
        {
            var pak = Read($"data/buildpaks/{name}.pak");
            Assert.Equal(pak, PakArchive.Write(PakArchive.Read(pak)));
        }

        var start = PakArchive.Read(Read("data/buildpaks/gamestartup.pak")).ToDictionary(e => e.Name, e => e.Data);
        var table = CompiledTok.ReadTables(start["skills_strings.bin"], start["skills_lines.bin"]);
        var shipped = table.ReadStream(start["skills.tok.brf"]);
        Assert.Equal(start["skills.tok.brf"], CompiledTok.WriteStream(shipped));
        var loose = CompiledTok.Tokenize(S(Read("data/config/skills.tok")));
        Assert.Equal(shipped.Count, loose.Count);
        int differ = shipped.Where((line, i) => CompiledTok.Key(table.Line(line)) != CompiledTok.Key(loose[i])).Count();
        Assert.Equal(7, differ); // Mongrel prerequisites and two description IDs

        // A no-op build must not touch the pak.
        var changed = new Dictionary<string, byte[]> { ["data/config/skills.tok"] = Read("data/config/skills.tok") };
        BuildPakSync.Apply(changed, p => bec.TryGetEntry(p, out var e) ? bec.Read(e) : null);
        Assert.Single(changed);
    }
}
