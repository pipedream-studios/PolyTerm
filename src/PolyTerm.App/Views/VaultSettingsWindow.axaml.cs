using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using PolyTerm.App.Vault;

namespace PolyTerm.App.Views;

/// <summary>
/// Chooses the external vault to use, if any, and sets it up (issue #73). Takes effect on the next launch: which
/// <c>ICredentialProvider</c>s are registered is decided once, in <see cref="AppCompositionRoot.BuildServiceProvider"/>,
/// before this window can exist.
///
/// The list of vaults, and each one's set-up note, settings, buttons and status line, come from its
/// <see cref="VaultDefinition"/> (issue #646), so this window names none of them.
/// </summary>
public sealed partial class VaultSettingsWindow : Window, IDisposable
{
    private const string OkColorKey = "PolyTerm.Status.Success.Text";
    private const string FailColorKey = "PolyTerm.Status.Danger.Text";

    /// <summary>Where a definition's <see cref="VaultDefinition.DocsPage"/> is read.</summary>
    private const string DocsBaseUrl = "https://github.com/pipedream-studios/PolyTerm/blob/main/";
    private static readonly TimeSpan s_statusPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>What's on screen for one vault.</summary>
    private sealed record VaultPanel(VaultDefinition Vault, StackPanel Panel, VaultWindowContext Context);

    /// <summary>The offered vaults, in the order they follow "None" in the list.</summary>
    private readonly List<VaultPanel> _vaults = [];

    private readonly Dictionary<VaultSetting, TextBox> _boxes = [];

    private Timer? _statusTimer;
    private int _statusCheckInFlight; // 0/1 guard so overlapping ticks are skipped, not queued — same convention as ComPortWatcherService.
    private volatile bool _disposed; // a tick already queued on the thread pool when Dispose runs must not post to the UI thread.

    public VaultSettingsWindow() : this(VaultRegistry.All)
    {
    }

    /// <param name="vaults">The vaults to offer, on the platforms each one names.</param>
    /// <param name="isPlatform">Says which platform this is; null for the one PolyTerm is running on.</param>
    internal VaultSettingsWindow(IReadOnlyList<VaultDefinition> vaults, Func<OSPlatform, bool>? isPlatform = null)
    {
        InitializeComponent();

        foreach (var vault in vaults.Where(v => v.IsOffered(isPlatform)))
            _vaults.Add(Build(vault));

        // A saved vault that isn't offered here selects its replacement, to show that one's set-up note (issue #503).
        // Nothing changes until Save.
        var chosen = App.Settings.VaultProvider;
        if (vaults.FirstOrDefault(v => string.Equals(v.Id, chosen, StringComparison.OrdinalIgnoreCase)) is { } saved
            && !saved.IsOffered(isPlatform))
            chosen = saved.ReplacementId;

        ProviderCombo.ItemsSource = _vaults.Select(v => v.Vault.DisplayName).Prepend("None (OS keychain only)").ToList();
        ProviderCombo.SelectedIndex = 1 + _vaults.FindIndex(v =>
            string.Equals(v.Vault.Id, chosen, StringComparison.OrdinalIgnoreCase));
        ShowSelected();
    }

    /// <summary>True while the status-poll timer is running: from <see cref="OnOpened"/> until close/dispose.</summary>
    internal bool IsStatusPollingActive => _statusTimer is not null;

    private VaultPanel? Selected =>
        ProviderCombo.SelectedIndex > 0 && ProviderCombo.SelectedIndex <= _vaults.Count
            ? _vaults[ProviderCombo.SelectedIndex - 1]
            : null;

    private VaultPanel Build(VaultDefinition vault)
    {
        var context = new VaultWindowContext(this, App.Services, App.Settings, vault,
            setting => _boxes.TryGetValue(setting, out var box) ? box.Text : null);
        var panel = new StackPanel { IsVisible = false };

        var note = new TextBlock { Text = vault.SetupNote, Margin = new(0, 0, 0, 8) };
        note.Classes.Add("note");
        panel.Children.Add(note);

        if (vault.DocsPage is { } page)
        {
            var guide = new HyperlinkButton
            {
                Name = $"{vault.Id}.docs",
                Content = "Set-up guide",
                NavigateUri = new Uri(DocsBaseUrl + page),
                FontSize = 12,
                Padding = default,
                Margin = new(0, 0, 0, 8),
            };
            AutomationProperties.SetAutomationId(guide, guide.Name);
            panel.Children.Add(guide);
        }

        foreach (var setting in vault.Settings.Where(s => s.Label is not null))
        {
            var label = new TextBlock { Text = setting.Label, FontSize = 12 };
            if (setting.Help is not null) ToolTip.SetTip(label, setting.Help);
            var box = new TextBox
            {
                Name = $"{setting.VaultId}.{setting.Key}",
                Text = setting.Format(App.Settings),
                Margin = new(0, 2, 0, 8),
            };
            AutomationProperties.SetAutomationId(box, box.Name);
            AutomationProperties.SetName(box, setting.Label);
            _boxes[setting] = box;
            panel.Children.Add(label);
            panel.Children.Add(box);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var action in vault.WindowActions(context))
        {
            var button = new Button
            {
                Name = action.Id,
                Content = action.Label,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new(0, 0, 0, 4),
            };
            AutomationProperties.SetAutomationId(button, action.Id);
            button.Click += async (_, _) => await RunAsync(action, button);
            buttons.Children.Add(button);
        }
        panel.Children.Add(buttons);

        VaultPanels.Children.Add(panel);
        return new VaultPanel(vault, panel, context);
    }

    /// <summary>
    /// Starts status polling only once the window is actually shown, not in the constructor. A window
    /// that's constructed but never opened (most headless tests) used to keep a thread-pool timer alive
    /// after its Avalonia app was torn down, and the next tick's <c>Dispatcher.UIThread.Post</c> crashed
    /// the process with an NRE (issue #289, the Windows variant of #221).
    /// </summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_disposed && _statusTimer is null)
            _statusTimer = new Timer(_ => PollStatus(), null, s_statusPollInterval, s_statusPollInterval);
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose()
    {
        _disposed = true;
        _statusTimer?.Dispose();
        _statusTimer = null;
    }

    private void ProviderCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e) => ShowSelected();

    private void ShowSelected()
    {
        foreach (var vault in _vaults) vault.Panel.IsVisible = vault == Selected;
        TestConnectionPanel.IsVisible = Selected is not null;
        TestConnectionResult.Text = "";
        ActionError.IsVisible = false;
    }

    /// <summary>
    /// Ticks every <see cref="s_statusPollInterval"/> while this window is open, silently refreshing the status line
    /// for the selected vault. The timer callback runs on a thread-pool thread, so it only posts work to the UI
    /// thread: the check reads text boxes.
    /// </summary>
    private void PollStatus()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _statusCheckInFlight, 1, 0) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await CheckAsync(verify: false).ConfigureAwait(true);
            }
            finally
            {
                Interlocked.Exchange(ref _statusCheckInFlight, 0);
            }
        });
    }

    /// <summary>Asks the selected vault for its status line. Never throws.</summary>
    private async Task CheckAsync(bool verify)
    {
        if (Selected is not { } selected) return;

        VaultReport report;
        try
        {
            report = await selected.Vault.CheckWindowAsync(selected.Context, verify).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            report = new VaultReport(false, $"Couldn't check {selected.Vault.DisplayName}: {ex.Message}");
        }

        // Another vault may have been selected while this one was being asked.
        if (selected == Selected) Show(report);
    }

    private void Show(VaultReport report)
    {
        ThemeResource.SetForegroundKey(TestConnectionResult, report.Ok ? OkColorKey : FailColorKey);
        TestConnectionResult.Text = report.Message;
    }

    /// <summary>Runs one of a vault's buttons and shows how it went. Never throws: it's called from a click.</summary>
    internal async Task RunAsync(VaultWindowAction action, Button? button = null)
    {
        if (button is not null) button.IsEnabled = false;
        ActionError.IsVisible = false;
        try
        {
            if (await action.RunAsync().ConfigureAwait(true) is { } report) Show(report);
        }
        catch (Exception ex)
        {
            ActionError.Text = $"{action.Failure ?? $"{action.Label.TrimEnd('…')} failed"}: {ex.Message}";
            ActionError.IsVisible = true;
        }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.VaultProvider = Selected?.Vault.Id ?? VaultRegistry.NoneId;
        foreach (var (setting, box) in _boxes) setting.Store(App.Settings, box.Text);

        App.Settings.Save();
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private async void TestConnection_Click(object? sender, RoutedEventArgs e)
    {
        TestConnectionButton.IsEnabled = false;
        TestConnectionResult.Foreground = null;
        TestConnectionResult.Text = "Checking…";

        try
        {
            await CheckAsync(verify: true).ConfigureAwait(true);
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }
}
