using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Gladius.Build;

namespace Gladius.Manager;

internal sealed partial class ManagerWindow
{
    private static readonly IBrush Ink = Brush.Parse("#101317");
    private static readonly IBrush PanelColor = Brush.Parse("#1C2128");
    private static readonly IBrush Line = Brush.Parse("#333B45");
    private static readonly IBrush Gold = Brush.Parse("#F2BE75");
    private static readonly IBrush Muted = Brush.Parse("#ABB5C3");
    private static readonly IBrush Mint = Brush.Parse("#82DCBD");
    private readonly Grid cards = new();
    private readonly ScrollViewer results = new();
    private readonly ScrollViewer inspector = new();
    private readonly ContentControl brandSlot = new();
    private readonly TextBlock registryState = Label("", 12, Muted);
    private readonly TextBlock heading = Label("Browse", 27);
    private readonly TextBlock total = Label("", 14, Muted);
    private readonly ComboBox source = new() { ItemsSource = new[] { "All sources", "Local", "Online" }, SelectedIndex = 0 };
    private readonly ComboBox installedFilter = new() { ItemsSource = new[] { "All", "Installed", "Not installed" }, SelectedIndex = 0 };
    private readonly ComboBox sort = new() { ItemsSource = new[] { "Name A–Z", "Name Z–A", "Not installed first" }, SelectedIndex = 0 };
    private Button updates = null!;
    private Button updateAll = null!;
    private Button installed = null!;
    private Button browse = null!;
    private Button applyOrder = null!;
    private Button discardOrder = null!;
    private Button[] actions = [];
    private Button? settingsButton;
    private TextBlock orderNotice = null!;
    private CancellationTokenSource? browsing;
    private int columns = 2;
    private int limit = 24;

    private sealed record ModCard(string Key, ProfileEntry? Entry, Mod? Local, RegistryMod? Remote, string? Error)
    {
        public string Name => Remote?.Name ?? Local?.Manifest.Name ?? Entry?.Id ?? Path.GetFileName(Key);
        public string Id => Remote?.Id ?? Local?.Manifest.Id ?? Entry?.Id ?? "";
        public string Version => Remote?.Version ?? Local?.Manifest.Version ?? "";
        public string Summary => Error ?? Remote?.Description ?? Local?.Manifest.Description ?? "";
        public string Publisher => Remote?.Repository.Split('/')[0] ?? Local?.Authors ?? "Local";
        public CatalogMod? Group { get; init; }
        public UpdateCheck? Check { get; init; }
        /// <summary>The registry listing a downloaded folder came from.</summary>
        public RegistryMod? Origin { get; init; }
        public string Kind => Error != null ? "Unavailable" : Remote?.Category ?? Local?.Category ?? "Other";
    }

    private Control BuildHub()
    {
        var root = new Grid { RowDefinitions = new("Auto,Auto,*,Auto") };
        var top = new DockPanel { Margin = new Thickness(26, 17) };
        var launch = Button("▶   Launch Gladius", () => Run("launch"), true);
        launch.IsVisible = OperatingSystem.IsWindows();
        var settings = Button("Settings", OpenSettings);
        settingsButton = settings;
        var bar = Row(settings, launch);
        DockPanel.SetDock(bar, Dock.Right);
        top.Children.Add(bar);
        var brand = Label("GLADIUS", 21, Gold);
        brand.FontWeight = FontWeight.Bold;
        brand.LetterSpacing = 3;
        var title = Label("Mod Manager", 17, Muted);
        title.Margin = new Thickness(0, 0, 26, 0);
        browse = Button("Browse", () => _ = ShowTab(false));
        installed = Button("Installed", () => _ = ShowTab(true));
        updates = Button("Updates", () => _ = ShowTab(false, true));
        brandSlot.Content = brand;
        brandSlot.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(Row(brandSlot, title, browse, installed, updates));
        LoadWordmark();
        top.SizeChanged += (_, e) => title.IsVisible = e.NewSize.Width >= 970;
        root.Children.Add(new Border { Background = PanelColor, BorderBrush = Line, BorderThickness = new Thickness(0,0,0,1), Child = top });

        var retry = Button("Try again", () => { Reload(); LoadOnline(); });
        DockPanel.SetDock(retry, Dock.Right);
        var viewLog = Button("View log", OpenLog);
        viewLog.Margin = new Thickness(8, 0);
        DockPanel.SetDock(viewLog, Dock.Right);
        var notice = new DockPanel();
        notice.Children.Add(retry);
        notice.Children.Add(viewLog);
        var problem = Label("Could not check for updates", 15);
        problem.FontWeight = FontWeight.SemiBold;
        notice.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children =
        {
            problem, Label("Installed mods still work. The log has the details if you want to report it.", 13, Muted)
        } });
        updateProblem.Child = notice;
        Grid.SetRow(updateProblem, 1);
        root.Children.Add(updateProblem);

        var body = new Grid { Margin = new Thickness(24, 20), ColumnDefinitions = new("*,330") };
        Grid.SetRow(body, 2);
        root.Children.Add(body);
        var center = new Grid { RowDefinitions = new("Auto,Auto,*"), Margin = new Thickness(0,0,20,0) };
        body.Children.Add(center);
        heading.FontWeight = FontWeight.SemiBold;
        var titles = new DockPanel { Margin = new Thickness(0,0,0,16) };
        var refresh = Button("Refresh", () => { Reload(); LoadOnline(); });
        DockPanel.SetDock(refresh, Dock.Right);
        titles.Children.Add(refresh);
        updateAll = Button("Update all", () => Run("update", "--all"), true);
        updateAll.Margin = new Thickness(0,0,8,0);
        DockPanel.SetDock(updateAll, Dock.Right);
        titles.Children.Add(updateAll);
        applyOrder = Button("Apply load order", () => Run("order", [.. pendingOrder!]), true);
        discardOrder = Button("Discard", DiscardOrder);
        orderNotice = Label("Unapplied changes", 13, Gold);
        var pendingBar = Row(orderNotice, discardOrder, applyOrder);
        pendingBar.Margin = new Thickness(0,0,8,0);
        DockPanel.SetDock(pendingBar, Dock.Right);
        titles.Children.Add(pendingBar);
        // Changing the install while gmm is writing it is unsafe; everything else stays usable.
        actions = [settings, launch, refresh, applyOrder, discardOrder];
        titles.Children.Add(Row(heading, total));
        center.Children.Add(titles);

        var filters = new DockPanel { Margin = new Thickness(0,0,0,16) };
        foreach (var filter in new[] { sort, source, installedFilter })
        {
            filter.Margin = new Thickness(10,0,0,0);
            filter.MinHeight = 38;
            filter.SelectionChanged += (_, _) => FilterChanged();
            DockPanel.SetDock(filter, Dock.Right);
            filters.Children.Add(filter);
        }
        filters.Children.Add(search);
        Grid.SetRow(filters, 1);
        center.Children.Add(filters);

        results.Content = cards;
        results.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        results.SizeChanged += (_, e) =>
        {
            int n = Math.Clamp((int)(e.NewSize.Width / 240), 1, 5);
            if (n != columns) { columns = n; Render(); }
        };
        Grid.SetRow(results, 2);
        center.Children.Add(results);
        inspector.Content = details;
        var panel = new Border { Background = PanelColor, CornerRadius = new(12), BorderThickness = new(1), BorderBrush = Line, Child = inspector };
        Grid.SetColumn(panel, 1);
        body.Children.Add(panel);

        var footer = new DockPanel { Margin = new Thickness(24, 8) };
        activityToggle = Button("Activity  ▴", () => ShowActivity(!activityDrawer.IsVisible));
        var status = Row(registryState, activityToggle);
        DockPanel.SetDock(status, Dock.Right);
        footer.Children.Add(status);
        var message = Label("", 13, Muted);
        message.TextWrapping = TextWrapping.NoWrap;
        message.TextTrimming = TextTrimming.CharacterEllipsis;
        message.Margin = new Thickness(0, 0, 18, 0);
        log.TextChanged += (_, _) =>
        {
            var lines = log.Text?.Trim().Split('\n');
            bool failed = lines != null && lines[0].StartsWith("Failed.", StringComparison.Ordinal);
            message.Text = lines == null ? "" : failed ? lines[0] : lines[^1];
            message.Foreground = failed ? Gold : Muted;
            if (failed) ShowActivity(true);
        };
        footer.Children.Add(message);

        // The activity drawer opens above the footer, inside the window, so the output sits next to
        // the mods it is about.
        log.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace");
        log.FontSize = 12;
        log.Background = Brushes.Transparent;
        log.BorderThickness = new Thickness(0);
        log.Padding = new Thickness(0);
        log.Foreground = Muted;
        var copy = Button("Copy", async () =>
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(log.Text ?? "");
        });
        var hide = Button("Hide", () => ShowActivity(false));
        var tools = Row(copy, Button("Open log", OpenLog), hide);
        DockPanel.SetDock(tools, Dock.Right);
        var drawerTitle = Label("ACTIVITY", 12, Gold);
        drawerTitle.LetterSpacing = 1.5;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(tools);
        header.Children.Add(drawerTitle);
        DockPanel.SetDock(header, Dock.Top);
        var drawer = new DockPanel { Margin = new Thickness(24, 12, 24, 12) };
        drawer.Children.Add(header);
        drawer.Children.Add(log);
        activityDrawer.Child = drawer;

        var bottom = new DockPanel();
        var footerBar = new Border { Background = PanelColor, Child = footer, BorderBrush = Line, BorderThickness = new Thickness(0,1,0,0) };
        DockPanel.SetDock(footerBar, Dock.Bottom);
        bottom.Children.Add(footerBar);
        bottom.Children.Add(activityDrawer);
        Grid.SetRow(bottom, 3);
        root.Children.Add(bottom);
        return root;
    }

    private readonly Border activityDrawer = new()
    {
        Background = Brush.Parse("#161A20"), BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0),
        Height = 220, IsVisible = false
    };
    private Button activityToggle = null!;

    private void ShowActivity(bool open)
    {
        activityDrawer.IsVisible = open;
        activityToggle.Content = open ? "Activity  ▾" : "Activity  ▴";
        if (open) log.CaretIndex = log.Text?.Length ?? 0;
    }

    private readonly Border updateProblem = new()
    {
        Background = Brush.Parse("#2E2124"), BorderBrush = Brush.Parse("#7A4A4F"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12), Margin = new Thickness(24, 16, 24, 0),
        IsVisible = false
    };

    private async void OpenLog()
    {
        try { await Launcher.LaunchFileInfoAsync(new FileInfo(AppLog.Ensure())); }
        catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
    }

    private async Task<bool> ShowTab(bool current, bool pending = false)
    {
        if ((current != showInstalled || pending != showUpdates) && !await ConfirmDiscardOrder()) return false;
        Remember();
        showUpdates = pending;
        inspector.ScrollToHome();
        showInstalled = current;
        search.Text = "";
        source.SelectedIndex = 0;
        installedFilter.SelectedIndex = 0;
        FilterChanged();
        Visit();
        return true;
    }

    private IEnumerable<string> SavedOrder => profile.Enabled.Select(m => m.Id);

    /// <summary>1-based place in the load order shown on screen, which may be a staged, unapplied one.</summary>
    private int LoadPosition(string id) =>
        (pendingOrder?.FindIndex(x => x.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? profile.IndexOf(id)) + 1;

    /// <summary>Stages a move; nothing changes on disk until Apply.</summary>
    private void StageMove(string id, string? anchor, bool after)
    {
        var order = pendingOrder?.ToList() ?? SavedOrder.ToList();
        int from = order.FindIndex(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (from < 0) return;
        var moving = order[from];
        order.RemoveAt(from);
        int at = anchor == null ? after ? order.Count : 0
            : order.FindIndex(x => x.Equals(anchor, StringComparison.OrdinalIgnoreCase)) + (after ? 1 : 0);
        order.Insert(at, moving);
        pendingOrder = order.SequenceEqual(SavedOrder, StringComparer.OrdinalIgnoreCase) ? null : order;
        Render();
    }

    private void DiscardOrder()
    {
        pendingOrder = null;
        Render();
    }

    /// <summary>Asks before throwing away a staged load order. True when there is nothing to lose or the player agrees.</summary>
    private async Task<bool> ConfirmDiscardOrder()
    {
        if (pendingOrder == null) return true;
        var dialog = new Window { Title = "Unapplied load order", Width = 440, Height = 220, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22), Spacing = 16, Children =
            {
                Label("Discard load order changes?", 18, Gold),
                Label("You reordered mods but haven't applied the new order.", 14, Muted),
                Row(Button("Keep editing", () => dialog.Close(false)), Button("Discard changes", () => dialog.Close(true), true))
            }
        };
        if (!await dialog.ShowDialog<bool>(this)) return false;
        DiscardOrder();
        return true;
    }

    private void FilterChanged()
    {
        limit = 24;
        results.ScrollToHome();
        Render();
    }

    private void Render()
    {
        cards.Children.Clear();
        cards.ColumnDefinitions.Clear();
        cards.RowDefinitions.Clear();
        details.Children.Clear();
        int available = checks.Count(c => c.CanUpdate);
        installed.Content = $"Installed  ({profile.Enabled.Count()})";
        updates.Content = $"Updates  ({available})";
        updateAll.IsVisible = showUpdates;
        updateProblem.IsVisible = browsing == null && catalog.Errors.Length > 0;
        updateAll.IsEnabled = available > 0 && browsing == null && !Working;
        foreach (var button in actions) button.IsEnabled = !Working;
        applyOrder.IsVisible = discardOrder.IsVisible = orderNotice.IsVisible = showInstalled && pendingOrder != null;
        foreach (var button in new[] { browse, installed, updates })
        {
            bool active = button == (showUpdates ? updates : showInstalled ? installed : browse);
            button.Background = active ? Line : Brushes.Transparent;
            button.Foreground = active ? Gold : Muted;
        }
        heading.Text = showUpdates ? "Updates" : showInstalled ? "Installed mods" : "Browse";
        sort.IsVisible = source.IsVisible = installedFilter.IsVisible = !showInstalled && !showUpdates;
        var states = checks.ToLookup(c => c.Installed.Id, StringComparer.OrdinalIgnoreCase);
        // A downloaded copy carries its registry listing, so its details can offer the other versions.
        IEnumerable<ModCard> items = local.Select(c => (c.Entry?.Enabled == true
            ? c with { Check = states[c.Id].FirstOrDefault() } : c) with { Group = c.Origin == null ? null
                : catalog.Mods.FirstOrDefault(g => g.Latest.Identity.Equals(c.Origin.Identity, StringComparison.OrdinalIgnoreCase)) });
        if (showUpdates)
        {
            items = items.Where(c => c.Check?.State is UpdateState.Available or UpdateState.Review or UpdateState.OtherSource)
                .Select(c => c with { Remote = c.Check!.Listing?.Latest, Group = c.Check.Listing })
                .OrderByDescending(c => c.Check!.CanUpdate);
        }
        else if (showInstalled) items = items.Where(c => c.Entry?.Enabled == true);
        else
        {
            if (source.SelectedIndex == 2) items = [];
            if (source.SelectedIndex != 1)
            {
                var known = local.ToLookup(c => c.Id, StringComparer.OrdinalIgnoreCase);
                items = items.Concat(catalog.Mods.Select(group =>
                {
                    var m = group.Latest;
                    // A download of the same release stands in for the listing, even if the registry now pins another commit.
                    var cached = known[m.Id].FirstOrDefault(c => Path.GetFileName(c.Key) == m.Key
                        || (c.Origin != null && Release.SameRelease(c.Origin, m)));
                    if (cached != null && source.SelectedIndex == 0 && group.Releases.Length == 1 && !group.IdConflict) return null;
                    var check = states[m.Id].FirstOrDefault(c => c.Listing == group);
                    return new ModCard(m.Key, null, null, m, null) { Group = group, Check = check };
                }).OfType<ModCard>());
            }
            // A registry card counts as installed when the installed mod came from that listing.
            if (installedFilter.SelectedIndex > 0)
                items = items.Where(c => (c.Entry?.Enabled == true || (c.Remote != null && c.Check != null))
                    == (installedFilter.SelectedIndex == 1));
            items = sort.SelectedIndex switch
            {
                1 => items.OrderByDescending(c => c.Name, StringComparer.OrdinalIgnoreCase),
                2 => items.OrderBy(c => c.Entry?.Enabled == true).ThenBy(c => c.Name),
                _ => items.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            };
        }
        string query = search.Text?.Trim() ?? "";
        var matches = items.Where(c => $"{c.Name} {c.Id} {c.Publisher} {c.Summary} {c.Remote?.Repository} {c.Kind}"
            .Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (showInstalled && pendingOrder != null) matches = matches.OrderBy(c => LoadPosition(c.Id)).ToList();
        total.Text = showUpdates ? $"{available} ready" : showInstalled ? "Load order  ·  drag to reorder" : $"{matches.Count} results";
        if (!matches.Take(showInstalled ? matches.Count : limit).Any(c => c.Key == selected)) selected = matches.FirstOrDefault()?.Key;
        if (matches.Count == 0)
        {
            string empty = query.Length > 0 || (installedFilter.SelectedIndex > 0 && !showInstalled && !showUpdates)
                ? "No matches. Try a different search or filter."
                : showUpdates ? browsing != null ? "Checking for updates…" : catalog.Errors.Length > 0 ? "Could not check for updates." : "No updates available."
                : showInstalled ? "No mods installed yet." : source.SelectedIndex == 2
                ? browsing != null ? "Loading online mods…" : "No online listings available."
                : "No mods found. Use Settings → Install local mod to choose a folder.";
            cards.Children.Add(Label(empty, 17, Muted));
            details.Children.Add(Label("Mod details", 21));
            details.Children.Add(Label("Choose a mod to see its description and options.", 14, Muted));
            return;
        }
        if (showInstalled)
        {
            RenderLoadOrder(matches);
            return;
        }

        for (int i = 0; i < columns; i++) cards.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        int index = 0;
        foreach (var item in matches.Take(limit))
        {
            if (index % columns == 0) cards.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var tile = Tile(item);
            Grid.SetColumn(tile, index % columns);
            Grid.SetRow(tile, index++ / columns);
            cards.Children.Add(tile);
            if (item.Key == selected) ShowDetails(item);
        }
        if (matches.Count > limit)
        {
            var more = Button("Show more", () => { limit += 24; Render(); });
            Grid.SetRow(more, cards.RowDefinitions.Count);
            cards.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            cards.Children.Add(more);
        }
    }

    private Button Tile(ModCard item)
    {
        var button = Button("", () => { Remember(); selected = item.Key; inspector.ScrollToHome(); Render(); Visit(); });
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0,0,12,14);
        button.Background = PanelColor;
        button.BorderBrush = item.Key == selected ? Gold : Line;
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(10);
        var content = new StackPanel { ClipToBounds = true };
        var cover = new Grid { Height = 110, ClipToBounds = true };
        cover.Children.Add(Artwork(item));
        string badge = showInstalled ? $"#{LoadPosition(item.Id)}" : item.Entry?.Enabled == true ? "Installed" : item.Kind;
        if (showUpdates) badge = item.Check!.Status;
        else if (item.Group?.IdConflict == true) badge = "ID conflict";
        else if (item.Check?.CanUpdate == true) badge = "Update available";
        cover.Children.Add(new Border { Background = Brush.Parse("#DD101317"), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10), Padding = new Thickness(9,4),
            CornerRadius = new(5), Child = Label(badge, 12, item.Entry?.Enabled == true ? Mint : Brushes.White) });
        content.Children.Add(cover);
        var text = new StackPanel { Margin = new Thickness(14,11,14,13), Spacing = 6 };
        var name = Label(item.Name, 16);
        name.FontWeight = FontWeight.SemiBold;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;
        var description = Label(item.Summary, 13, Muted);
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        description.MaxLines = 2;
        description.Height = 38;
        text.Children.Add(name);
        text.Children.Add(description);
        var byline = Label($"{item.Publisher}    ·    v{item.Version}", 12, Gold);
        byline.TextWrapping = TextWrapping.NoWrap;
        byline.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(byline);
        content.Children.Add(text);
        button.Content = new Border { CornerRadius = new(9), ClipToBounds = true, Child = content };
        button.ContextMenu = Menu(item);
        return button;
    }

    private const double OrderRowHeight = 74;

    private void RenderLoadOrder(List<ModCard> items)
    {
        cards.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        var list = new StackPanel { Spacing = 8, Margin = new Thickness(0,0,12,0) };
        cards.Children.Add(list);
        var rows = new List<Border>();
        foreach (var item in items)
        {
            var row = OrderRow(item);
            rows.Add(row);
            list.Children.Add(row);
            if (item.Key == selected) ShowDetails(item);
        }
        for (int i = 0; i < rows.Count; i++) Reorderable(list, rows, items, i);
    }

    private Border OrderRow(ModCard item)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,Auto,Auto,*,Auto") };
        var handle = Label("≡", 22, Muted);
        handle.Margin = new Thickness(0,0,12,0);
        grid.Children.Add(handle);
        var position = Label($"#{LoadPosition(item.Id)}", 15, Gold);
        position.FontWeight = FontWeight.SemiBold;
        position.Width = 38;
        Grid.SetColumn(position, 1);
        grid.Children.Add(position);
        var thumbnail = new Border { Width = 84, Height = 50, CornerRadius = new(6), ClipToBounds = true,
            Margin = new Thickness(0,0,14,0), Child = Artwork(item) };
        Grid.SetColumn(thumbnail, 2);
        grid.Children.Add(thumbnail);
        var name = Label(item.Name, 16);
        name.FontWeight = FontWeight.SemiBold;
        var summary = Label(item.Summary, 13, item.Error == null ? Muted : Gold);
        foreach (var text in new[] { name, summary })
        {
            text.TextWrapping = TextWrapping.NoWrap;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        var words = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { name, summary } };
        Grid.SetColumn(words, 3);
        grid.Children.Add(words);
        bool moved = pendingOrder != null && LoadPosition(item.Id) != profile.IndexOf(item.Id) + 1;
        string state = moved ? $"Moved from #{profile.IndexOf(item.Id) + 1}" : item.Check?.CanUpdate == true ? "Update available" : "";
        var tags = new StackPanel { Spacing = 3, Margin = new Thickness(14,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        tags.Children.Add(new TextBlock { Text = $"v{item.Version}", FontSize = 12, Foreground = Gold, HorizontalAlignment = HorizontalAlignment.Right });
        if (state.Length > 0)
            tags.Children.Add(new TextBlock { Text = state, FontSize = 12, Foreground = moved ? Gold : Mint, HorizontalAlignment = HorizontalAlignment.Right });
        Grid.SetColumn(tags, 4);
        grid.Children.Add(tags);
        var row = new Border
        {
            Height = OrderRowHeight, Background = PanelColor, CornerRadius = new(10), Padding = new Thickness(14,10),
            BorderThickness = new Thickness(1), BorderBrush = item.Key == selected ? Gold : Line, Child = grid,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), ContextMenu = Menu(item)
        };
        return row;
    }

    // Press and drag a row to move it; the other rows slide aside to show where it will land.
    private void Reorderable(StackPanel list, List<Border> rows, List<ModCard> items, int source)
    {
        var row = rows[source];
        Point? start = null;
        bool dragging = false;
        int target = source;
        void Reset()
        {
            dragging = false;
            target = source;
            foreach (var other in rows) other.RenderTransform = null;
            row.ZIndex = 0;
            row.Opacity = 1;
        }
        row.PointerPressed += (_, e) =>
        {
            if (Working || !e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(list);
            e.Pointer.Capture(row);
            e.Handled = true;
        };
        row.PointerMoved += (_, e) =>
        {
            if (start is not { } origin) return;
            double delta = e.GetPosition(list).Y - origin.Y;
            if (!dragging && Math.Abs(delta) < 6) return;
            dragging = true;
            row.ZIndex = 1;
            row.Opacity = 0.9;
            double step = OrderRowHeight + list.Spacing;
            target = Math.Clamp(source + (int)Math.Round(delta / step), 0, rows.Count - 1);
            for (int i = 0; i < rows.Count; i++)
            {
                double shift = i == source ? delta
                    : i > source && i <= target ? -step
                    : i < source && i >= target ? step : 0;
                rows[i].RenderTransform = new TranslateTransform(0, shift);
            }
            double y = e.GetPosition(results).Y;
            double edge = y < 40 ? y - 40 : y > results.Bounds.Height - 40 ? y - results.Bounds.Height + 40 : 0;
            if (edge != 0) results.Offset = results.Offset.WithY(Math.Max(0, results.Offset.Y + edge / 2));
        };
        row.PointerReleased += (_, e) =>
        {
            if (start == null) return;
            start = null;
            bool moved = dragging;
            int to = target;
            e.Pointer.Capture(null);
            if (!moved)
            {
                Remember();
                selected = items[source].Key;
                Render();
                Visit();
            }
            else if (to == source) Reset();
            else StageMove(items[source].Id, items[to].Id, after: to > source);
        };
        row.PointerCaptureLost += (_, _) =>
        {
            if (start == null) return;
            start = null;
            Reset();
        };
    }

    private ContextMenu Menu(ModCard item)
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true, bool whileBusy = false)
        {
            var entry = new MenuItem { Header = header, IsEnabled = enabled && (whileBusy || !Working) };
            entry.Click += (_, _) =>
            {
                try { action(); }
                catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
            };
            menu.Items.Add(entry);
        }
        var installedEntry = item.Entry?.Enabled == true ? item.Entry : null;
        if (installedEntry is { } entry)
        {
            int index = LoadPosition(entry.Id) - 1;
            int count = profile.Enabled.Count();
            if (item.Check?.CanUpdate == true)
                Add($"Update to {item.Check.Listing!.Latest.Version}", () => Run("update", entry.Id));
            Add("Move to top", () => StageMove(entry.Id, null, after: false), index > 0);
            Add("Move to bottom", () => StageMove(entry.Id, null, after: true), index + 1 < count);
            if (entry.Settings?.Count > 0 || item.Local?.Settings.Count > 0)
                Add("Reset settings", () => Run("reset", entry.Id));
        }
        else if (item.Error == null && (item.Local != null || item.Remote != null))
        {
            int index = profile.IndexOf(item.Id);
            bool replaces = index >= 0 && profile.Mods[index].Enabled;
            Add(IsQueued(item) ? "Remove from queue" : replaces ? "Replace installed version"
                : item.Remote != null ? "Download and install" : "Install", () => Install(item), !IsInstalling(item), whileBusy: true);
        }
        if (item.Remote == null && Directory.Exists(item.Key))
            Add("Open folder", () => _ = Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(item.Key)));
        if (installedEntry != null)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            Add("Uninstall", () => Run("uninstall", installedEntry.Id));
        }
        return menu;
    }

    private Button Act(Button button)
    {
        button.IsEnabled = !Working;
        return button;
    }

    private readonly Dictionary<string, CatalogMod> histories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loadingHistory = new(StringComparer.OrdinalIgnoreCase);
    private string? detailsIdentity;

    private async void LoadHistory(CatalogMod group)
    {
        string identity = group.Latest.Identity;
        if (!loadingHistory.Add(identity)) return;
        var owner = catalog;
        try
        {
            var history = await ModCatalog.HistoryAsync(registry, group);
            if (catalog != owner) return;
            histories[identity] = history;
            // Redraw only if the player is still on this mod and hasn't picked a version yet.
            if (detailsIdentity?.Equals(identity, StringComparison.OrdinalIgnoreCase) == true
                && (listing == null || listing.Key == group.Latest.Key)) Render();
        }
        catch (Exception ex) { log.Text = ex.Message; AppLog.Write(ex); }
        finally
        {
            loadingHistory.Remove(identity);
        }
    }

    private void ShowDetails(ModCard item)
    {
        details.Children.Clear();
        var view = details.Children;
        listing = item.Remote;
        var mod = item.Local;
        var entry = item.Entry;
        int index = profile.IndexOf(item.Id);
        bool hasId = index >= 0 && profile.Mods[index].Enabled;
        view.Add(new Border { CornerRadius = new(8), ClipToBounds = true, Height = 135, Child = Artwork(item) });
        view.Add(Label($"{item.Kind.ToUpperInvariant()}     /     v{item.Version}", 12, Gold));
        var title = Label(item.Name, 23);
        title.FontWeight = FontWeight.SemiBold;
        view.Add(title);
        if (item.Publisher != "Local") view.Add(Label($"By {item.Publisher}", 14));
        view.Add(Label(item.Summary, 14, item.Error == null ? Muted : Gold));
        detailsIdentity = item.Group?.Latest.Identity;
        if (item.Group is { } listed)
        {
            // The index only has the latest version; the full list loads from the registry in the background.
            var group = histories.GetValueOrDefault(listed.Latest.Identity) ?? listed;
            if (group == listed) LoadHistory(listed);
            if (group.IdConflict) view.Add(Label("Multiple repositories publish this ID. Check the author before installing.", 14, Gold));
            if (group.Disputed) view.Add(Label("Registries disagree on this release. Review the source and file hashes.", 14, Gold));
            // The version shown: the one picked, else the downloaded copy's, else the newest.
            var shown = listing ?? item.Origin;
            var release = shown == null ? group.Releases[0]
                : group.Releases.FirstOrDefault(r => r.Mod.Key == shown.Key || Release.SameRelease(r.Mod, shown));
            if (group.Releases.Length > 1 || release == null)
            {
                var versions = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = group.Releases.Select(r => $"{r.Mod.Version} · {r.Mod.Commit[..8]} · {r.Registries[0]}").ToArray(),
                    SelectedIndex = release == null ? -1 : Array.IndexOf(group.Releases, release) };
                versions.SelectionChanged += (_, _) =>
                {
                    if (versions.SelectedIndex >= 0 && group.Releases[versions.SelectedIndex] != release)
                        ShowDetails(item with { Remote = group.Releases[versions.SelectedIndex].Mod, Group = group });
                };
                view.Add(versions);
                if (release == null) view.Add(Label($"Your copy, {shown!.Version}, is no longer offered by the registry.", 13, Gold));
            }
            else if (group == listed && loadingHistory.Contains(listed.Latest.Identity))
                view.Add(Label("Checking for other versions…", 13, Muted));
            if (release != null) view.Add(Label("Listed by " + string.Join(", ", release.Registries), 13, Muted));
        }
        if (item.Check is { } check)
        {
            string comparison = check.Listing == null ? "" : $"  →  {check.Listing.Latest.Version}";
            // An unfinished check is reported once, in the banner above, not on each mod.
            string status = check.State == UpdateState.Unknown ? "" : $"  ·  {check.Status}";
            view.Add(Label($"Installed {check.Installed.Version}{comparison}{status}", 14, Gold));
            if (check.State == UpdateState.OtherSource)
                view.Add(Label("This ID also appears under another source. Review the publisher before replacing it.", 13, Muted));
            if (check.CanUpdate && (listing == null || listing.Key == check.Listing!.Latest.Key))
                view.Add(Act(Button($"Update to {check.Listing!.Latest.Version}", () => Run("update", check.Installed.Id), true)));
        }
        var changes = listing?.Changelog ?? item.Check?.Listing?.Latest.Changelog ?? mod?.Changelog;
        if (!string.IsNullOrWhiteSpace(changes))
        {
            view.Add(Label("CHANGELOG", 12, Gold));
            view.Add(Label(changes, 14));
        }
        if (entry?.Enabled == true && !showUpdates)
        {
            // Picking another version of an installed download offers to switch to it, older or newer.
            if (item.Remote is { } picked && item.Origin is { } installedFrom && !Release.SameRelease(picked, installedFrom))
                view.Add(Act(Button($"Install version {picked.Version} instead", () => Run("online"), true)));
            if (!showInstalled)
            {
                view.Add(Button("Manage installed mod", () => _ = ShowTab(true), true));
                view.Add(Act(Button("Uninstall", () => Run("uninstall", entry.Id))));
            }
            else
            {
                view.Add(Label($"Load order   {LoadPosition(entry.Id)} of {profile.Enabled.Count()}   ·   Later mods win", 13, Muted));
                view.Add(Label(pendingOrder == null ? "Drag mods in the list to reorder. Right-click for more options."
                    : "Click Apply load order to install the new order.", 13, pendingOrder == null ? Muted : Gold));
                view.Add(Act(Button("Uninstall", () => Run("uninstall", entry.Id))));
                foreach (var setting in mod?.Settings ?? [])
                {
                    var choice = new ComboBox { ItemsSource = setting.Choices, SelectedItem = setting.Value, MinWidth = 100, IsEnabled = !Working };
                    choice.SelectionChanged += (_, _) =>
                    {
                        if (choice.SelectedItem is string value && value != setting.Value) Run("set", entry.Id, setting.Key, value);
                    };
                    view.Add(Label(setting.Label));
                    view.Add(choice);
                }
                if (entry.Settings?.Count > 0 || mod?.Settings.Count > 0)
                    view.Add(Act(Button("Reset settings", () => Run("reset", entry.Id))));
            }
        }
        else if ((listing != null || (mod != null && !showUpdates)) &&
            !(item.Check?.CanUpdate == true && listing?.Key == item.Check.Listing?.Latest.Key) &&
            !(item.Check?.State == UpdateState.Current && listing?.Key == item.Check.Listing?.Latest.Key))
        {
            if (mod?.ModifiesEmulator == true) view.Add(Label("Installation also modifies the emulator.", 14, Gold));
            // Stays usable while another change runs: a click then queues the install.
            var install = Button(IsInstalling(item) ? "Installing…" : IsQueued(item) ? "Queued · click to remove"
                : hasId ? "Replace installed version" : listing == null ? "Install" : "Download and install",
                () => Install(item with { Remote = listing }), !IsQueued(item));
            install.IsEnabled = !IsInstalling(item);
            view.Add(install);
        }
        // Where a mod comes from is detail for those who want it: collapsed unless opened, and it stays
        // open for that mod across refreshes.
        var source = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        try
        {
            var origin = listing ?? ModRegistry.Origin(item.Key);
            if (origin != null)
            {
                source.Children.Add(Label($"{origin.Repository}   ·   {origin.Files.Count} files", 13));
                source.Children.Add(Label("SHA-256 verified before installation", 13, Mint));
                if (item.Group?.Disputed == true || item.Check?.State == UpdateState.Review)
                    source.Children.Add(new Expander { Header = "File hashes", Content = new SelectableTextBlock
                    {
                        Text = string.Join("\n", origin.Files.Select(f => $"{f.Key}  {f.Value}")),
                        TextWrapping = TextWrapping.Wrap, FontSize = 12
                    } });
            }
            source.Children.Add(new SelectableTextBlock { Text = origin?.Source ?? item.Key, FontSize = 13,
                Foreground = Muted, TextWrapping = TextWrapping.Wrap });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            source.Children.Add(Label(ex.Message, 14, Gold));
        }
        // A bare text link, not a boxed expander, so it stays out of the way.
        bool open = openSources.Contains(item.Key);
        source.IsVisible = open;
        var toggle = new TextBlock
        {
            Text = open ? "Hide source" : "Source details", FontSize = 12, Foreground = Brush.Parse("#6B7480"),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Margin = new Thickness(0, 6, 0, 0)
        };
        toggle.PointerEntered += (_, _) => toggle.Foreground = Muted;
        toggle.PointerExited += (_, _) => toggle.Foreground = Brush.Parse("#6B7480");
        toggle.PointerPressed += (_, _) =>
        {
            open = !open;
            if (open) openSources.Add(item.Key); else openSources.Remove(item.Key);
            source.IsVisible = open;
            toggle.Text = open ? "Hide source" : "Source details";
        };
        view.Add(toggle);
        view.Add(source);
    }

    private readonly HashSet<string> openSources = [];
}
