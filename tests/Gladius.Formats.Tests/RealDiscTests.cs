using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

/// <summary>Runs only when GMM_ORIGINAL_PACKAGE names an unmodified GOD package header
/// (for example the copy in %LOCALAPPDATA%\GladiusModManager\backup\4C410008\DefaultPackage).</summary>
public sealed class RealDiscFactAttribute : FactAttribute
{
    public const string Variable = "GMM_ORIGINAL_PACKAGE";
    public static string? Package => Environment.GetEnvironmentVariable(Variable);

    public RealDiscFactAttribute()
    {
        if (string.IsNullOrEmpty(Package) || !File.Exists(Package))
            Skip = $"Set {Variable} to an unmodified Gladius package header to run.";
    }
}

public sealed class RealDiscTests
{
    [RealDiscFact]
    public void Every_original_directory_reencodes_byte_for_byte()
    {
        using var package = GodPackage.Open(RealDiscFactAttribute.Package!);
        var fs = new Xdvdfs(package);
        var entries = fs.Enumerate().ToList();
        var children = entries.ToLookup(e => e.Path[..e.Path.LastIndexOf('/')]);
        var directories = entries.Where(e => e.IsDirectory)
            .Select(e => (e.Path, e.StartSector, e.Size))
            .Prepend(("", fs.RootSector, fs.RootSize)).ToList();

        Assert.Equal(252, directories.Count);
        foreach (var (path, sector, size) in directories)
        {
            var original = new byte[size];
            package.Read((long)sector * Xdvdfs.SectorSize, original);
            var records = children[path]
                .Select(c => new XdvdfsRecord(c.Path[(c.Path.LastIndexOf('/') + 1)..], c.StartSector, c.Size, c.Attributes))
                .ToList();
            Assert.True(original.AsSpan().SequenceEqual(XdvdfsDirectory.Encode(records)), $"Directory '{path}/' differs.");
        }
    }

    [RealDiscFact]
    public void Original_disc_matches_the_builder_assumptions()
    {
        using var package = GodPackage.Open(RealDiscFactAttribute.Package!);
        var fs = new Xdvdfs(package);
        var entries = fs.Enumerate().ToList();
        Assert.Equal(766, entries.Count(e => !e.IsDirectory));
        Assert.All(entries.Where(e => !e.IsDirectory), e =>
        {
            Assert.Equal(XdvdfsDirectory.FileAttribute, e.Attributes);
            Assert.NotEqual(0u, e.Size);
        });
        Assert.All(entries.Where(e => e.IsDirectory), e => Assert.Equal(XdvdfsDirectory.DirectoryAttribute, e.Attributes));

        using var xbe = fs.OpenFile(fs.Find("default.xbe")!);
        Assert.Equal(0x4C410008u, XbeHeader.ReadTitleId(xbe));
    }
}
