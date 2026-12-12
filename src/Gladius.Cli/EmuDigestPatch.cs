using Gladius.Formats.Containers;

namespace Gladius.Cli;

/// <summary>
/// Manages the one-time emulator patch that makes native XBE code mods possible on the official
/// Microsoft emulator. Fusion's recompiled <c>XeLoadSection</c> rejects a section whose SHA-1 digest
/// does not match the (signed) header. Flipping its <c>jne</c> to <c>jmp</c> makes every section-digest
/// check pass, so a mod can edit section bytes while leaving the header — and thus the RSA signature —
/// untouched. See docs/research/platform-and-formats.md, Test H.
/// </summary>
/// <remarks>
/// The site is found by a byte signature rather than a fixed offset, so it survives the recompiled
/// DLL being at a different place (the hash-named <c>xefu_*.dll</c> can change between emulator
/// versions). An Xbox-app update or "Repair" reverts the DLL, so the patch is re-checked and
/// re-applied on each install.
/// </remarks>
internal static class EmuDigestPatch
{
    // XeLoadSection: test al,al ; jne +0x57 ; mov edi,0xC0000190   (al = section-digest match)
    private static readonly byte[] Vanilla = [0x84, 0xC0, 0x75, 0x57, 0xBF, 0x90, 0x01, 0x00, 0xC0];
    private static readonly byte[] Patched = [0x84, 0xC0, 0xEB, 0x57, 0xBF, 0x90, 0x01, 0x00, 0xC0];
    private const int FlipIndex = 2; // the jne/jmp opcode within the signature
    private const string BackupName = "emu-xefu.bak";

    public enum State { NotFound, Unpatched, Patched }

    /// <summary>The Gladius "Content" folder that holds Emu.exe and the xefu_*.dll modules.
    /// The package is <c>...\Content\Game\DefaultPackage</c>, so Content is two folders up.</summary>
    public static string ContentDir(string package) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(package))!)!;

    private static IEnumerable<string> Candidates(string contentDir) =>
        Directory.Exists(contentDir) ? Directory.GetFiles(contentDir, "xefu_*.dll") : [];

    /// <summary>Finds the unique DLL and offset of the digest-check site, and whether it's patched.</summary>
    private static (string Dll, int Offset, State State)? Locate(string contentDir)
    {
        (string, int, State)? found = null;
        foreach (var dll in Candidates(contentDir))
        {
            var bytes = File.ReadAllBytes(dll);
            int v = IndexOf(bytes, Vanilla), p = IndexOf(bytes, Patched);
            if (v >= 0 && p >= 0) throw new InvalidOperationException($"{Path.GetFileName(dll)} contains the digest-check site twice; refusing to guess.");
            if (v < 0 && p < 0) continue;
            if (found != null) throw new InvalidOperationException("The digest-check site was found in more than one emulator module; refusing to guess.");
            found = v >= 0 ? (dll, v + FlipIndex, State.Unpatched) : (dll, p + FlipIndex, State.Patched);
        }
        return found;
    }

    public static State Status(string contentDir) => Locate(contentDir)?.State ?? State.NotFound;

    /// <summary>Applies the patch (idempotent). Returns false when the site can't be found.</summary>
    public static bool Apply(string contentDir, string backupDir)
    {
        var site = Locate(contentDir);
        if (site is null) return false;
        var (dll, offset, state) = site.Value;
        if (state == State.Patched) return true;

        Directory.CreateDirectory(backupDir);
        File.Copy(dll, Path.Combine(backupDir, BackupName), overwrite: true);
        File.WriteAllText(Path.Combine(backupDir, BackupName + ".path"), dll);
        using var fs = new FileStream(dll, FileMode.Open, FileAccess.ReadWrite);
        fs.Position = offset;
        fs.WriteByte(0xEB); // jne -> jmp
        Console.WriteLine($"Emulator patched for native code mods: {Path.GetFileName(dll)} (digest check bypassed).");
        return true;
    }

    /// <summary>Reverts the patch. Returns false when nothing was patched.</summary>
    public static bool Remove(string contentDir)
    {
        var site = Locate(contentDir);
        if (site is null || site.Value.State != State.Patched) return false;
        var (dll, offset, _) = site.Value;
        using var fs = new FileStream(dll, FileMode.Open, FileAccess.ReadWrite);
        fs.Position = offset;
        fs.WriteByte(0x75); // jmp -> jne
        Console.WriteLine($"Emulator patch removed: {Path.GetFileName(dll)} (digest check restored).");
        return true;
    }

    public static int RunApply(string package)
    {
        Install.EnsureNotRunning();
        if (!Apply(ContentDir(package), Install.DefaultBackupDir(TitleOf(package))))
        {
            Console.WriteLine("Could not find the emulator's digest-check site. Is this the Gladius install, and a supported emulator version?");
            return 1;
        }
        return 0;
    }

    public static int RunRemove(string package)
    {
        Install.EnsureNotRunning();
        if (!Remove(ContentDir(package))) Console.WriteLine("The emulator is not patched; nothing to do.");
        return 0;
    }

    private static uint TitleOf(string package)
    {
        using var g = GodPackage.Open(Path.GetFullPath(package));
        return g.TitleId;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}
