using Gladius.Cli;
using Gladius.Formats.Containers;

namespace Gladius.Research;

internal static class Program
{
    private const string Usage = Poke.Usage + "\n" + """
          gmm-research emu-patch <pkg>
          gmm-research emu-unpatch <pkg>
        """;

    public static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case [] or ["--help"]:
                    Console.WriteLine(Usage);
                    return 0;
                case ["poke", var package, var path, .. var edits]:
                    return Poke.Run(package, path, edits);
                case ["unpoke", var undo]:
                    return Poke.Unpoke(undo);
                case ["emu-patch", var apply]:
                    return RunApply(apply);
                case ["emu-unpatch", var remove]:
                    return RunRemove(remove);
                default:
                    Console.Error.WriteLine(Usage);
                    return 1;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
            or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunApply(string package)
    {
        Install.EnsureNotRunning();
        if (!EmuDigestPatch.Apply(EmuDigestPatch.ContentDir(package), Install.DefaultBackupDir(TitleOf(package))))
        {
            Console.WriteLine("Could not find the emulator's digest-check site. Is this the Gladius install, and a supported emulator version?");
            return 1;
        }
        return 0;
    }

    private static int RunRemove(string package)
    {
        Install.EnsureNotRunning();
        if (!EmuDigestPatch.Remove(EmuDigestPatch.ContentDir(package))) Console.WriteLine("The emulator is not patched; nothing to do.");
        return 0;
    }

    private static uint TitleOf(string package)
    {
        using var g = GodPackage.Open(Path.GetFullPath(package));
        return g.TitleId;
    }
}
