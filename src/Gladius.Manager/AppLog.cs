using System.Reflection;

namespace Gladius.Manager;

/// <summary>
/// Errors the manager hit, with enough detail for a bug report, in
/// <c>%LOCALAPPDATA%\GladiusModManager\logs\manager.log</c>. Past 1 MiB the file moves to
/// <c>manager.old.log</c> and a new one starts. Writing never throws.
/// </summary>
internal static class AppLog
{
    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GladiusModManager", "logs");
    public static string FilePath { get; } = Path.Combine(Folder, "manager.log");

    private const long Limit = 1 << 20;
    private static readonly object Gate = new();
    private static bool started;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > Limit)
                    File.Move(FilePath, Path.Combine(Folder, "manager.old.log"), overwrite: true);
                using var writer = File.AppendText(FilePath);
                if (!started)
                {
                    string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
                    writer.WriteLine($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  Gladius Mod Manager {version}  ·  {Environment.OSVersion} ===");
                    started = true;
                }
                writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message.TrimEnd()}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void Write(Exception ex) => Write(ex.ToString());

    /// <summary>Makes sure the file exists so it can be opened, even before anything went wrong.</summary>
    public static string Ensure()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            if (!File.Exists(FilePath)) File.WriteAllText(FilePath, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return FilePath;
    }
}
