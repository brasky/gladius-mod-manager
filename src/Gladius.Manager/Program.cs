using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Gladius.Build;
using Gladius.Cli;
using Gladius.Formats.Containers;

namespace Gladius.Manager;

internal sealed class App : Application
{
    /// <summary>The argument that makes this EXE run as gmm, so the release can ship as one file.</summary>
    public const string GmmSwitch = "--gmm";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] != GmmSwitch)
            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        // A windowed EXE has no console, so write UTF-8 to the pipes the manager reads.
        var utf8 = new System.Text.UTF8Encoding(false);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        return Gladius.Cli.Program.Main(args[1..]);
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ManagerWindow(desktop.Args ?? []);
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed partial class ManagerWindow : Window
{
    private readonly string profilePath;
    private string? folder;
    private readonly StackPanel details = new() { Spacing = 12, Margin = new Thickness(20) };
    private readonly TextBox search = new() { Watermark = "Search mods, authors or descriptions", MinHeight = 38 };
    private readonly TextBox package = new() { Watermark = "Select DefaultPackage" };
    private readonly TextBox log = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private ModProfile profile = new();
    private readonly List<ModCard> local = [];
    private string? selected;
    private bool busy;
    private bool showInstalled;
    private readonly ModRegistry registry = new();
    private ModCatalog catalog = new([]);
    private InstallRecord? record;
    private UpdateCheck[] checks = [];
    private bool showUpdates;
    private RegistryMod? listing;
    private CancellationTokenSource? downloading;
    /// <summary>Installs waiting for the one running now, in click order.</summary>
    private readonly List<QueuedInstall> queue = [];
    /// <summary>The key of the mod being installed now, if the running job is an install.</summary>
    private string? installing;

    /// <summary>
    /// A change is running or queued. Launch, updates and the other changes stay disabled until the queue
    /// is empty, including the moment between one queued install and the next.
    /// </summary>
    private bool Working => busy || installing != null || queue.Count > 0;

    private sealed record QueuedInstall(string Key, string Name, RegistryMod? Remote);
    private List<string>? pendingOrder;
    private readonly Avalonia.Media.Imaging.Bitmap? logo;

    public ManagerWindow(string[] args)
    {
        Title = "Gladius Mod Manager";
        Width = 1280;
        Height = 850;
        MinWidth = 900;
        MinHeight = 648;
        Background = Ink;
        profilePath = args.Length > 0 ? Path.GetFullPath(args[0]) : ModProfile.DefaultPath("4C410008");
        package.Text = DetectPackage();
        logo = LoadLogo(package.Text);
        if (logo != null) Icon = new WindowIcon(logo);
        Content = BuildHub();
        Closing += async (_, e) =>
        {
            if (!busy && pendingOrder != null)
            {
                e.Cancel = true;
                if (await ConfirmDiscardOrder()) Close();
                return;
            }
            downloading?.Cancel();
            e.Cancel = busy;
            if (!busy) browsing?.Cancel();
        };
        search.TextChanged += (_, _) => FilterChanged();
        log.Text = package.Text == null ? "Choose the Gladius game file in Settings." : "Gladius detected. Close the game before changing mods.";
        Reload();
        HookNavigation();
        Visit();
        Opened += (_, _) => { LoadOnline(); CheckForAppUpdate(); };
    }

    // The logo is read from the player's own install (Content\Logo.png, next to the Game folder) so the
    // repository never carries the game's artwork. Without it the header shows the wordmark text alone.
    private static Avalonia.Media.Imaging.Bitmap? LoadLogo(string? packagePath)
    {
        var folders = new[] { packagePath, PlayerCommand.DefaultPackage }
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => Path.GetDirectoryName(Path.GetDirectoryName(p)))
            .OfType<string>();
        foreach (var folder in folders)
        {
            string path = Path.Combine(folder, "Logo.png");
            try { if (File.Exists(path)) return new Avalonia.Media.Imaging.Bitmap(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return null;
    }

    private static string? DetectPackage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        const string path = PlayerCommand.DefaultPackage;
        if (!File.Exists(path)) return null;
        try
        {
            using var game = GodPackage.Open(path);
            return game.TitleId == 0x4C410008 ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static TextBlock Label(string text, double size = 15, IBrush? color = null) => new()
    {
        Text = text, FontSize = size, Foreground = color ?? Brushes.WhiteSmoke,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.AddRange(controls);
        return row;
    }

    private Button Button(string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text };
        button.CornerRadius = new CornerRadius(7);
        button.Padding = new Thickness(14, 9);
        button.Background = Line;
        button.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        if (primary)
        {
            button.Background = Gold;
            button.Foreground = Ink;
            button.FontWeight = FontWeight.SemiBold;
        }
        button.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
        };
        return button;
    }

    private async void PickFolder()
    {
        try
        {
            var result = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a mod or library folder" });
            if (result.FirstOrDefault()?.TryGetLocalPath() is string path)
            {
                if (File.Exists(Path.Combine(path, "mod.toml")))
                {
                    Run("install", path);
                    return;
                }
                if (!await ShowTab(false)) return;
                folder = path;
                source.SelectedIndex = 1;
                Reload();
            }
        }
        catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
    }

    private static RegistryMod? DownloadOrigin(string directory)
    {
        try { return ModRegistry.Origin(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    private void Reload()
    {
        try
        {
            var backup = ModsCommand.BackupDir(null);
            record = InstallRecord.Load(backup);
            profile = ModProfile.Load(profilePath).ForInstalled(record);
            if (record == null && File.Exists(Path.Combine(backup, "backup.json")))
                log.Text = "Installation unknown. Restore Original Game in Settings before changing mods.";
            checks = catalog.CheckAll(record, profile);
            local.Clear();
            foreach (var entry in profile.Mods)
            {
                try { local.Add(new(entry.Path, entry, entry.Resolve(), null, null) { Origin = DownloadOrigin(entry.Path) }); }
                catch (Exception ex) { local.Add(new(entry.Path, entry, null, null, ex.Message)); }
            }
            // A staged order survives refreshes, but not a change in which mods are installed; once
            // applied it matches the saved order and is dropped.
            if (pendingOrder != null && (pendingOrder.SequenceEqual(SavedOrder, StringComparer.OrdinalIgnoreCase)
                || !pendingOrder.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(SavedOrder.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)))
                pendingOrder = null;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (folder != null)
                foreach (var item in CatalogItem.Browse(folder))
                    if (!profile.Mods.Any(m => m.Path.Equals(item.Directory, comparison)))
                        local.Add(new(item.Directory, null, item.Mod, null, item.Error) { Origin = DownloadOrigin(item.Directory) });
        }
        catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
        Render();
    }

    /// <summary>A newer release of the manager, once the startup check has found one.</summary>
    private AppRelease? appUpdate;

    private async void CheckForAppUpdate()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            appUpdate = await AppVersion.CheckAsync(http, ModRegistry.DefaultRepository, AppVersion.Current);
            if (appUpdate != null && settingsButton != null)
            {
                settingsButton.Content = "Settings  (!)";
                settingsButton.Foreground = Gold;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            AppLog.Write($"Checking for a newer version of the manager failed: {ex.Message}");
        }
    }

    private async void LoadOnline()
    {
        browsing?.Cancel();
        using var request = new CancellationTokenSource();
        browsing = request;
        catalog = new([]);
        checks = [];
        histories.Clear();
        registryState.Text = "Refreshing catalog…";
        Render();
        try
        {
            var sources = ModRegistry.Sources.Enabled.ToArray();
            var result = await ModCatalog.LoadAsync(registry, sources, request.Token);
            if (request.IsCancellationRequested) return;
            catalog = result;
            checks = catalog.CheckAll(record, profile);
            registryState.Text = $"{sources.Length - result.Errors.Length}/{sources.Length} sources   ·   {result.Mods.Length} online";
            if (result.Errors.Length > 0)
            {
                log.Text = string.Join("\n", result.Errors);
                AppLog.Write("Could not check for updates:\n  " + string.Join("\n  ", result.Errors));
            }
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            registryState.Text = "Registry unavailable";
            catalog = new([], ex.Message);
            log.Text = ex.Message;
            AppLog.Write("Could not check for updates:\n" + ex);
        }
        finally
        {
            if (browsing == request)
            {
                browsing = null;
                Render();
            }
        }
    }

    private void Run(string verb, params string[] args) => Execute(verb, args, listing, null);

    /// <summary>
    /// Installs a mod from Browse, or queues it when another change is running. Clicking a queued mod
    /// again takes it out of the queue.
    /// </summary>
    private void Install(ModCard item)
    {
        var job = new QueuedInstall(item.Remote?.Key ?? item.Key, item.Name, item.Remote);
        if (installing == job.Key) return;
        if (queue.FindIndex(q => q.Key == job.Key) is int index and >= 0)
        {
            queue.RemoveAt(index);
            log.Text = $"Removed {job.Name} from the queue.";
        }
        else if (Working)
        {
            queue.Add(job);
            log.Text = $"Queued {job.Name}. It installs after the current change ({queue.Count} waiting).";
        }
        else
        {
            Start(job);
            return;
        }
        Render();
    }

    private void Start(QueuedInstall job) =>
        Execute(job.Remote != null ? "online" : "install", job.Remote != null ? [] : [job.Key], job.Remote, job.Key);

    private bool IsQueued(ModCard item) => queue.Any(q => q.Key == (item.Remote?.Key ?? item.Key));

    private bool IsInstalling(ModCard item) => installing != null && installing == (item.Remote?.Key ?? item.Key);

    private async void Execute(string verb, string[] args, RegistryMod? chosenListing, string? installKey)
    {
        // Only the queue itself may start a change while others are waiting.
        if (busy || (installKey == null && Working)) return;
        installing = installKey;
        try
        {
            // Installing, removing or launching would leave a staged load order behind, so ask first.
            if (verb is "install" or "online" or "uninstall" or "restore" or "launch" && !await ConfirmDiscardOrder()) return;
            string path = package.Text?.Trim() ?? "";
            bool timed = verb != "launch";
            if (verb != "launch")
            {
                if (!File.Exists(path)) throw new InvalidDataException("Choose the game's DefaultPackage file first.");
                using var game = GodPackage.Open(path);
                if (game.TitleId != 0x4C410008) throw new InvalidDataException("Select the Gladius package.");
            }
            if (verb == "online")
            {
                var chosen = chosenListing ?? throw new InvalidOperationException("Select a mod first.");
                SetBusy(true);
                downloading = new CancellationTokenSource();
                log.Text = $"Verifying {chosen.Name}…";
                var progress = new Progress<string>(message => { if (downloading != null) log.Text = message; });
                var token = downloading.Token;
                string directory = await Task.Run(() => registry.FetchAsync(chosen, progress, token), token);
                token.ThrowIfCancellationRequested();
                downloading.Dispose();
                downloading = null;
                verb = "install";
                args = [directory];
            }
            string? plan = verb == "restore" ? "Remove all installed mods? Your mod folders will be kept, but their settings will not." : null;
            if (verb == "install")
            {
                var mod = Mod.Load(args[0]);
                if (mod.ModifiesEmulator) plan = $"Installing {mod.Manifest.Name} will also modify the emulator.";
                int index = profile.IndexOf(mod.Manifest.Id);
                if (index >= 0 && profile.Mods[index].Enabled && profile.Mods[index].Path != args[0])
                {
                    var old = profile.Mods[index];
                    plan = $"Replace {old.Id} from {ModRegistry.Origin(old.Path)?.Source ?? old.Path}\nwith {mod.Manifest.Version} from {ModRegistry.Origin(args[0])?.Source ?? args[0]}?\n" + plan;
                    args = [args[0], "--replace"];
                }
            }
            if (verb == "update")
            {
                var updates = checks.Where(c => c.CanUpdate && (args[0] == "--all" || c.Installed.Id == args[0])).ToArray();
                if (updates.Length == 0) return;
                args = [args[0], "--plan", UpdateCheck.Plan(updates)];
                plan = string.Join("\n", updates.Select(c => $"{c.Listing!.Latest.Identity}   {c.Installed.Version} → {c.Listing.Latest.Version}"));
            }
            if (plan != null)
            {
                var dialog = new Window { Title = "Confirm " + verb, Width = 490, Height = 370,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner };
                dialog.Content = new ScrollViewer { Content = new StackPanel
                {
                    Margin = new Thickness(22), Spacing = 16, Children =
                    {
                        Label("Close Gladius before continuing.", 18, Gold), Label(path), Label(plan),
                        Row(Button("Cancel", () => dialog.Close(false)), Button("Confirm " + verb, () => dialog.Close(true), true))
                    }
                } };
                if (!await dialog.ShowDialog<bool>(this)) return;
            }
            SetBusy(true);
            log.Text = $"Running {verb}…";
            // Installs run in a separate process: this same EXE, started as gmm.
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            start.ArgumentList.Add(App.GmmSwitch);
            start.ArgumentList.Add(verb);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            if (timed)
            {
                start.ArgumentList.Add("--game");
                start.ArgumentList.Add(path);
                start.ArgumentList.Add("--profile");
                start.ArgumentList.Add(profilePath);
            }
            using var process = Process.Start(start)!;
            var timer = Stopwatch.StartNew();
            var errors = process.StandardError.ReadToEndAsync();
            var output = new System.Text.StringBuilder();
            while (await process.StandardOutput.ReadLineAsync() is string line)
            {
                if (timed) output.Append($@"[{timer.Elapsed:mm\:ss}] ");
                output.AppendLine(line);
                if (timed)
                {
                    log.Text = output.ToString();
                    log.CaretIndex = log.Text.Length;
                }
            }
            await process.WaitForExitAsync();
            string error = await errors;
            log.Text = (process.ExitCode == 0 ? "" : "Failed. ") + error + output;
            if (process.ExitCode != 0)
                AppLog.Write($"gmm {verb} {string.Join(" ", args)} failed (exit code {process.ExitCode}):\n{error}{output}");
            log.CaretIndex = process.ExitCode == 0 ? log.Text.Length : 0;
            // Installing leaves the player where they are, so they can keep picking mods.
            if (timed && process.ExitCode == 0 && verb is "restore" or "uninstall") _ = ShowTab(false);
        }
        catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
        finally
        {
            downloading?.Dispose();
            downloading = null;
            busy = false;
            installing = null;
            Cursor = null;
            if (verb != "launch") Reload();
            else Render();
            if (queue.Count > 0)
            {
                var next = queue[0];
                queue.RemoveAt(0);
                Dispatcher.UIThread.Post(() => Start(next));
            }
        }
    }

    // Only actions that change the install are disabled; browsing, searching and reading details keep
    // working. The arrow-with-spinner cursor shows work is running without blocking the pointer.
    private void SetBusy(bool on)
    {
        busy = on;
        Cursor = on ? new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.AppStarting) : null;
        Render();
    }
}
