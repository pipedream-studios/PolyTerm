using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.App.Theming;
using PolyTerm.App.ViewModels;
using Serilog;

namespace PolyTerm.App.Views;

/// <summary>
/// SPIKE (#440/#441), throwaway. The main toolbar built from a saved layout of stable action IDs, and the
/// theme and icon-pack menus. Each action reuses the window's existing click handler, as the command
/// palette already does, so behaviour can't drift.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// What an action is. <see cref="State"/>, when set, makes the button stateful: it picks the icon, label,
    /// colour token and what Execute does from the current state (the one-button recording toggle).
    /// </summary>
    private sealed record ActionDef(
        string Id, string Label, string Tooltip, string Glyph, Action Execute,
        Func<MainViewModel, bool>? Enabled = null,
        Func<MainViewModel, bool>? Visible = null,
        Func<MainViewModel, bool>? Checked = null,
        string? ColorToken = null,
        string? AutomationId = null,
        Func<MainViewModel, (string IconId, string Label, string? Token, Action Execute)>? State = null);

    internal static readonly string[] DefaultMainToolbar =
    [
        "action.connection.new", "action.connection.quick", "action.shell.new", "separator",
        "action.sftp.toggle", "action.recording.start", "action.recording.pause", "action.recording.resume",
        "action.recording.stop", "separator", "action.broadcast.toggle", "action.macros.manage",
        "spacer", "action.app.exit",
    ];

    private Dictionary<string, ActionDef>? _actions;
    private readonly List<(ToolbarItem Item, ActionDef Def)> _toolbarItems = [];
    private SessionTabViewModel? _watchedTab;

    private Dictionary<string, ActionDef> BuildActions()
    {
        var e = new RoutedEventArgs();
        static bool HasTab(MainViewModel vm) => vm.ActiveTab is not null;
        ActionDef[] all =
        [
            new("action.connection.new",   "New",       "New SSH Connection…",          "➕", () => NewConnection_Click(this, e), AutomationId: "NewConnectionButton"),
            new("action.connection.quick", "Quick",     "Quick Connect (Ctrl+Shift+K)", "⚡", () => QuickConnect_Click(this, e), AutomationId: "QuickConnectButton"),
            new("action.shell.new",        "Shell",     "New Local Shell",              "🐚", () => NewLocalShell_Click(this, e), AutomationId: "NewLocalShellButton"),
            new("action.sftp.toggle",      "SFTP",      "Toggle SFTP Panel",            "📁", () => ToggleSftp_Click(this, e),
                Enabled: vm => vm.ActiveTab?.CanOpenSftp == true),
            new("action.recording.start",  "Record",    "Start Recording…",             "⏺", () => StartRecording_Click(this, e),
                Enabled: HasTab, Visible: vm => vm.ActiveTab?.IsRecording != true, ColorToken: "PolyTerm.Recording.Active"),
            new("action.recording.pause",  "Pause",     "Pause Recording",              "⏸", () => ToggleRecordingPause_Click(this, e),
                Visible: vm => vm.ActiveTab?.IsRecordingActive == true),
            new("action.recording.resume", "Resume",    "Resume Recording",             "⏵", () => ToggleRecordingPause_Click(this, e),
                Visible: vm => vm.ActiveTab?.IsRecordingPaused == true, ColorToken: "PolyTerm.Recording.Active"),
            new("action.recording.stop",   "Stop",      "Stop Recording",               "⏹", () => StopRecording_Click(this, e),
                Visible: vm => vm.ActiveTab?.IsRecording == true),
            new("action.recording.toggle", "Record",    "Record / Pause / Resume",      "⏺", () => { },
                Enabled: HasTab,
                State: vm => vm.ActiveTab switch
                {
                    { IsRecordingActive: true } => ("action.recording.pause",  "Pause",  null,                       () => ToggleRecordingPause_Click(this, e)),
                    { IsRecordingPaused: true } => ("action.recording.resume", "Resume", "PolyTerm.Recording.Paused", () => ToggleRecordingPause_Click(this, e)),
                    _                           => ("action.recording.start",  "Record", "PolyTerm.Recording.Active", () => StartRecording_Click(this, e)),
                }),
            new("action.broadcast.toggle", "Broadcast", "Toggle Broadcast Mode",        "📢", () => (DataContext as MainViewModel)?.ToggleBroadcastCommand.Execute(null),
                Checked: vm => vm.BroadcastEnabled),
            new("action.macros.manage",    "Macros",    "Manage Macros",                "📜", () => Macros_Click(this, e)),
            new("action.app.exit",         "Exit",      "Exit",                         "🚪", () => Exit_Click(this, e)),
        ];
        return all.ToDictionary(a => a.Id);
    }

    /// <summary>Builds both halves of the toolbar (before and after "spacer") from the saved layout, or the default.</summary>
    private void BuildToolbar()
    {
        _actions ??= BuildActions();
        var layout = App.Settings.ToolbarMain is { Count: > 0 } saved ? saved : [.. DefaultMainToolbar];
        var left = new ObservableCollection<ToolbarItem>();
        var right = new ObservableCollection<ToolbarItem>();
        var target = left;
        _toolbarItems.Clear();

        foreach (var id in layout)
        {
            if (id == "spacer") { target = right; continue; }
            if (id == "separator") { target.Add(new ToolbarItem { Id = "separator" }); continue; }
            if (!_actions.TryGetValue(id, out var def))
            {
                // Kept in settings (a newer build may know it), just not shown.
                Log.Information("Toolbar layout names unknown action {Id}; not shown", id);
                continue;
            }
            var item = new ToolbarItem
            {
                Id = def.Id,
                AutomationId = def.AutomationId ?? $"ToolbarButton.{def.Id}",
                Command = new RelayCommand(() => Execute(def)),
                Label = def.Label, Tooltip = def.Tooltip, IconId = def.Id, FallbackGlyph = def.Glyph,
            };
            _toolbarItems.Add((item, def));
            target.Add(item);
        }

        ToolbarLeft.ItemsSource = left;
        ToolbarRight.ItemsSource = right;
        RefreshToolbar();
    }

    private void Execute(ActionDef def)
    {
        if (DataContext is MainViewModel vm && def.State is { } state) state(vm).Execute();
        else def.Execute();
    }

    private void RefreshToolbar()
    {
        if (DataContext is not MainViewModel vm) return;
        foreach (var (item, def) in _toolbarItems)
        {
            var token = def.ColorToken;
            if (def.State is { } state)
            {
                var s = state(vm);
                item.IconId = s.IconId;
                item.Label = s.Label;
                item.Tooltip = s.Label + " recording";
                token = s.Token;
            }
            item.IsEnabled = def.Enabled?.Invoke(vm) ?? true;
            item.IsVisible = def.Visible?.Invoke(vm) ?? true;
            item.IsChecked = def.Checked?.Invoke(vm) ?? false;
            // Production would bind the token as a DynamicResource; looking it up here is enough for a spike,
            // re-run on every theme change (ActualThemeVariantChanged below).
            item.IconBrush = (token is not null && this.TryFindResource(token, ActualThemeVariant, out var r) ? r as IBrush : null)
                             ?? (this.TryFindResource("ButtonForeground", ActualThemeVariant, out var fg) ? fg as IBrush : Brushes.Gray);
        }
        // Hide a separator with nothing visible on one side of it.
        foreach (var list in new[] { ToolbarLeft.ItemsSource, ToolbarRight.ItemsSource }.OfType<IList<ToolbarItem>>())
            for (var i = 0; i < list.Count; i++)
                if (list[i].IsSeparator)
                    list[i].IsVisible = list.Take(i).Reverse().TakeWhile(x => !x.IsSeparator).Any(x => x.IsVisible)
                                        && list.Skip(i + 1).TakeWhile(x => !x.IsSeparator).Any(x => x.IsVisible);
    }

    /// <summary>Call once DataContext is set: follows the view model, its active tab, and theme changes.</summary>
    private void WireToolbarState()
    {
        if (DataContext is not MainViewModel vm) return;
        vm.PropertyChanged += OnMainVmChanged;
        ActualThemeVariantChanged += (_, _) => RefreshToolbar();
        WatchTab(vm.ActiveTab);
        BuildToolbar();
    }

    private void OnMainVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveTab)) WatchTab((sender as MainViewModel)?.ActiveTab);
        RefreshToolbar();
    }

    private void WatchTab(SessionTabViewModel? tab)
    {
        if (_watchedTab is not null) _watchedTab.PropertyChanged -= OnTabChanged;
        _watchedTab = tab;
        if (tab is not null) tab.PropertyChanged += OnTabChanged;
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e) => RefreshToolbar();

    /// <summary>View → Theme and View → Icon Pack, built from what loaded.</summary>
    private void BuildAppearanceMenus()
    {
        var themeItems = new List<object>
        {
            ThemeItem("_Dark", "Dark"), ThemeItem("_Light", "Light"), ThemeItem("_System Default", "Default"), new Separator(),
        };
        themeItems.AddRange(ThemeManager.Themes.Select(t => ThemeItem(t.Name, t.Id)));
        ThemeMenu.ItemsSource = themeItems;

        IconPackMenu.ItemsSource = IconPacks.Packs.Select(p =>
        {
            var item = new MenuItem { Header = p.Name };
            item.Click += (_, _) =>
            {
                IconPacks.Select(p.Id);
                App.Settings.IconPack = p.Id;
                App.Settings.Save();
            };
            return item;
        }).ToList();
    }

    private static MenuItem ThemeItem(string header, string setting)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => SetAndSaveTheme(setting);
        return item;
    }
}
