using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Gladius.Build;

namespace Gladius.Manager;

internal sealed partial class ManagerWindow
{
    private async void OpenSettings()
    {
        var dialog = new Window
        {
            Title = "Settings", Background = Ink, Width = 640, Height = 660,
            MinWidth = 560, MinHeight = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = new StackPanel { Spacing = 14, Margin = new Thickness(26) };
        var sources = new StackPanel { Spacing = 8 };
        var input = new TextBox { Watermark = "GitHub owner/repo or repository URL" };
        var notice = Label("Only add registries you trust. Enabled registries are shared with the CLI.", 14, Muted);
        var game = new TextBox { Text = package.Text, Watermark = "Select DefaultPackage" };
        bool restore = false;
        bool pickLocal = false;
        bool changed = false;
        using var cancel = new CancellationTokenSource();
        dialog.Closed += (_, _) => cancel.Cancel();

        void RefreshSources()
        {
            sources.Children.Clear();
            var saved = ModRegistry.Sources.Entries();
            foreach (var source in saved)
            {
                string repo = source.Repository;
                bool active = source.Enabled;
                bool builtin = repo.Equals(ModRegistry.DefaultRepository, StringComparison.OrdinalIgnoreCase);
                var row = new DockPanel();
                var controls = Row();
                controls.Children.Add(Button(active ? "Disable" : "Enable", () =>
                {
                    try
                    {
                        ModRegistry.Sources.Toggle(repo, !active);
                        changed = true;
                        RefreshSources();
                    }
                    catch (Exception ex) { notice.Text = ex.Message; }
                }));
                if (!builtin) controls.Children.Add(Button("Remove", () =>
                {
                    try
                    {
                        ModRegistry.Sources.Remove(repo);
                        changed = true;
                        notice.Text = "Registry removed. Installed mods are unchanged.";
                        RefreshSources();
                    }
                    catch (Exception ex) { notice.Text = ex.Message; }
                }));
                DockPanel.SetDock(controls, Dock.Right);
                row.Children.Add(controls);
                var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(Label(repo, 15));
                info.Children.Add(Label((active ? "Enabled" : "Disabled") + (builtin ? "   ·   Built-in default" : ""), 13, active ? Mint : Muted));
                row.Children.Add(info);
                sources.Children.Add(new Border { Background = PanelColor, CornerRadius = new CornerRadius(8),
                    BorderBrush = active ? Gold : Line, BorderThickness = new Thickness(1), Padding = new Thickness(14), Child = row });
            }
        }

        async void SelectSource(string value)
        {
            try
            {
                string name = ModRegistry.RepositoryName(value);
                body.IsEnabled = false;
                notice.Text = $"Checking {name}…";
                var result = await registry.BrowseAsync(name, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                ModRegistry.Configure(name);
                changed = true;
                notice.Text = $"Using {name} with {result.Mods.Length} mods.";
                input.Text = "";
                RefreshSources();
            }
            catch (Exception ex) { notice.Text = ex.Message; }
            finally { body.IsEnabled = true; }
        }

        async void ChooseGame()
        {
            try
            {
                var files = await dialog.StorageProvider.OpenFilePickerAsync(new() { Title = "Choose Gladius DefaultPackage" });
                if (files.FirstOrDefault()?.TryGetLocalPath() is string path) game.Text = path;
            }
            catch (Exception ex) { notice.Text = ex.Message; }
        }

        static DockPanel Field(TextBox box, Button action)
        {
            var row = new DockPanel();
            action.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
            row.Children.Add(box);
            return row;
        }

        body.Children.Add(Label("Settings", 26));
        body.Children.Add(Label("Mod registries", 18, Gold));
        body.Children.Add(sources);
        body.Children.Add(Field(input, Button("Add registry", () => SelectSource(input.Text ?? ""), true)));
        body.Children.Add(notice);
        body.Children.Add(new Separator());
        body.Children.Add(Label("Local mods", 18, Gold));
        body.Children.Add(Label("Choose a folder with mod.toml to install it, or a folder of mods to list them under Browse. Extract archives first.", 13, Muted));
        body.Children.Add(Button("Install local mod…", () => { pickLocal = true; dialog.Close(); }));
        body.Children.Add(new Separator());
        body.Children.Add(Label("Gladius game file", 18, Gold));
        body.Children.Add(Field(game, Button("Choose file…", ChooseGame)));
        body.Children.Add(Label("The manager checks the default Xbox location at startup. This override lasts until you close the manager.", 13, Muted));
        body.Children.Add(Button("Restore Original Game…", () => { restore = true; dialog.Close(); }));
        body.Children.Add(new Separator());
        body.Children.Add(Label("Troubleshooting", 18, Gold));
        body.Children.Add(Label("The log records errors such as failed update checks and installs. Attach it when you report a problem.", 13, Muted));
        body.Children.Add(new TextBox { Text = AppLog.FilePath, IsReadOnly = true });
        var logNotice = Label("", 13, Muted);
        body.Children.Add(Row(
            Button("Open log", async () =>
            {
                try { await dialog.Launcher.LaunchFileInfoAsync(new FileInfo(AppLog.Ensure())); }
                catch (Exception ex) { logNotice.Text = ex.Message; }
            }),
            Button("Show in folder", async () =>
            {
                try
                {
                    AppLog.Ensure();
                    await dialog.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(AppLog.Folder));
                }
                catch (Exception ex) { logNotice.Text = ex.Message; }
            }),
            logNotice));
        body.Children.Add(new Separator());
        body.Children.Add(Label("About", 18, Gold));
        body.Children.Add(Label("Gladius Mod Manager " + AppVersion.Display, 14));
        if (appUpdate is { } update)
        {
            body.Children.Add(Label($"(!)  Version {update.Version} is available.", 14, Gold));
            body.Children.Add(new HyperlinkButton
            {
                Content = "Download it from GitHub", NavigateUri = new Uri(update.Url), Padding = new Thickness(0), Foreground = Gold
            });
        }
        string project = "https://github.com/" + ModRegistry.DefaultRepository;
        body.Children.Add(new HyperlinkButton
        {
            Content = project["https://".Length..], NavigateUri = new Uri(project), Padding = new Thickness(0),
            Foreground = Gold
        });
        var done = Button("Done", () => dialog.Close(), true);
        done.HorizontalAlignment = HorizontalAlignment.Right;
        body.Children.Add(done);
        dialog.Content = new ScrollViewer { Content = body };
        try { RefreshSources(); }
        catch (Exception ex) { notice.Text = ex.Message; }
        await dialog.ShowDialog(this);
        package.Text = game.Text;
        if (changed) LoadOnline();
        if (restore) Run("restore");
        else if (pickLocal) PickFolder();
    }
}
