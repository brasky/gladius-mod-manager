using Avalonia.Input;
using Avalonia.Interactivity;

namespace Gladius.Manager;

// Back/forward through tabs and selected mods, like a browser: mouse side buttons, Alt+Left/Right
// and the keyboard's Browser Back/Forward keys.
internal sealed partial class ManagerWindow
{
    private sealed record View(bool Installed, bool Updates, string? Selected);

    private const int HistoryLimit = 100;
    private readonly List<View> history = [];
    private int position = -1;

    private View Current => new(showInstalled, showUpdates, selected);

    private void HookNavigation()
    {
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)) return;
            e.Handled = true;
            Travel(kind == PointerUpdateKind.XButton1Pressed ? -1 : 1);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            int step = e.Key switch
            {
                Key.BrowserBack => -1,
                Key.BrowserForward => 1,
                Key.Left when e.KeyModifiers == KeyModifiers.Alt => -1,
                Key.Right when e.KeyModifiers == KeyModifiers.Alt => 1,
                _ => 0
            };
            if (step == 0) return;
            e.Handled = true;
            Travel(step);
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Call before changing the view: the current entry takes what is actually on screen,
    /// including a selection Render chose on its own.</summary>
    private void Remember()
    {
        if (position >= 0) history[position] = Current;
    }

    /// <summary>Call after changing the view. Drops the forward entries, like a browser.</summary>
    private void Visit()
    {
        var now = Current;
        if (position >= 0 && history[position] == now) return;
        history.RemoveRange(position + 1, history.Count - position - 1);
        history.Add(now);
        if (history.Count > HistoryLimit) history.RemoveAt(0);
        position = history.Count - 1;
    }

    private async void Travel(int step)
    {
        int target = position + step;
        if (target < 0 || target >= history.Count) return;
        Remember();
        var view = history[target];
        bool tabChanges = view.Installed != showInstalled || view.Updates != showUpdates;
        if (tabChanges && !await ConfirmDiscardOrder()) return;
        position = target;
        selected = view.Selected;
        inspector.ScrollToHome();
        if (tabChanges)
        {
            showInstalled = view.Installed;
            showUpdates = view.Updates;
            search.Text = "";
            source.SelectedIndex = 0;
            installedFilter.SelectedIndex = 0;
            FilterChanged();
        }
        else Render();
    }
}
