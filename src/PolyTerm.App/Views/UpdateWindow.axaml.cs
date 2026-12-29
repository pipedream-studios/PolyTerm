using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.Updates;

namespace PolyTerm.App.Views;

/// <summary>
/// Checks for a newer PolyTerm and says what it found, or shows a release that an automatic check found
/// (issue #687). Where PolyTerm can update itself, it also downloads the update and starts installing it (issue #690).
/// </summary>
public sealed partial class UpdateWindow : Window
{
    private readonly UpdateChecker? _checker;
    private readonly Updater? _updater;
    /// <summary>Cancelled when the window closes.</summary>
    private readonly CancellationToken _closed;
    private LatestRelease? _release;
    /// <summary>The downloaded update, kept in case the user chooses not to close PolyTerm yet. Deleted with the window.</summary>
    private VerifiedUpdate? _ready;
    /// <summary>The installer is working. Closing the window now would delete the update it's using.</summary>
    private bool _installing;

    /// <summary>The newer version it has offered, or null if it hasn't offered one.</summary>
    internal LatestRelease? Offered { get; private set; }

    /// <summary>Opens a web page, and says whether it could. Tests replace it.</summary>
    internal Func<Uri, Task<bool>> OpenPage { get; set; }

    /// <summary>How many sessions closing PolyTerm would end.</summary>
    internal Func<int> OpenSessions { get; init; } = () => 0;

    /// <summary>Closes PolyTerm, so that the update can be installed.</summary>
    internal Action Quit { get; init; } = () => { };

    /// <summary>For the XAML loader.</summary>
    public UpdateWindow()
    {
        InitializeComponent();
        OpenPage = Launcher.LaunchUriAsync;
        var closed = new CancellationTokenSource();
        _closed = closed.Token;
        Closing += (_, e) => e.Cancel |= _installing;
        Closed += (_, _) =>
        {
            closed.Cancel();
            _ready?.Dispose();
        };
    }

    /// <param name="found">The release to show, or null to check for one when the window opens.</param>
    /// <param name="updater">Null when PolyTerm can't update itself.</param>
    internal UpdateWindow(UpdateChecker checker, LatestRelease? found = null, Updater? updater = null) : this()
    {
        _checker = checker;
        _updater = updater;
        if (found is not null)
        {
            Show(new UpdateCheckResult.Available(found));
            return;
        }
        HeadlineLabel.Text = "Checking for updates…";
        DetailLabel.IsVisible = false;
        Opened += async (_, _) => await CheckAsync();
    }

    /// <summary>Says that an update wasn't installed, after PolyTerm closed for it and started again (issue #691).</summary>
    internal static UpdateWindow ForFailure(string reason)
    {
        var window = new UpdateWindow();
        window.Progress.IsVisible = false;
        window.Say("PolyTerm wasn't updated", $"{reason} Nothing was changed. To try again, choose Help > Check for Updates.");
        return window;
    }

    private async Task CheckAsync()
    {
        UpdateCheckResult result;
        try
        {
            result = await _checker!.CheckAsync(_closed);
        }
        catch (OperationCanceledException)
        {
            return; // The window was closed.
        }
        catch (Exception ex)
        {
            // Such as the settings file that can't be written. The window mustn't stay at "Checking…".
            result = new UpdateCheckResult.Failed(ex.Message);
        }
        if (_closed.IsCancellationRequested) return;

        KeepCentreWhenItGrows();
        Show(result);
    }

    /// <summary>
    /// Keeps the window's middle where it is when the result makes it taller. It would otherwise only grow
    /// downwards, which can put its buttons below the screen. The middle is noted first, because some window
    /// managers move a window that grows.
    /// </summary>
    private void KeepCentreWhenItGrows()
    {
        var middle = Position.Y + Bounds.Height * DesktopScaling / 2;
        SizeChanged += Grown;

        void Grown(object? sender, SizeChangedEventArgs e)
        {
            if (!e.HeightChanged) return;
            SizeChanged -= Grown;

            var top = (int)(middle - e.NewSize.Height * DesktopScaling / 2);
            if (Screens.ScreenFromWindow(this) is { } screen) top = Math.Max(top, screen.WorkingArea.Y);
            Position = Position.WithY(top);
        }
    }

    private void Show(UpdateCheckResult result)
    {
        Progress.IsVisible = false;
        switch (result)
        {
            case UpdateCheckResult.Available { Release: var release }:
                Offered = release;
                var package = _checker!.Package;
                // A package's files come from its package manager, not from us or the download page.
                UpdateButton.IsVisible = package is null && _updater?.CanInstall(release) == true;
                ShowRelease(release, $"PolyTerm {release.Version} is available",
                    package?.Advice ?? (UpdateButton.IsVisible ? _updater!.Notice : _updater?.Obstacle));
                DownloadButton.IsVisible = package is null && !UpdateButton.IsVisible;
                // Skipping only affects the check PolyTerm makes by itself.
                SkipButton.IsVisible = _checker.AutomaticChecksPossible;
                break;
            case UpdateCheckResult.NotForThisPlatform { Release: var release }:
                ShowRelease(release, $"PolyTerm {release.Version} is out, but not for this computer",
                    "It has no download for this kind of computer yet.");
                break;
            case UpdateCheckResult.Failed { Message: var message }:
                Say("PolyTerm couldn't check for updates", message);
                break;
            default:
                Say("PolyTerm is up to date", _checker!.Running is { } running ? $"You have version {running}." : null);
                break;
        }
    }

    private void ShowRelease(LatestRelease release, string headline, string? detail)
    {
        _release = release;
        var having = _checker!.Running is { } running ? $"You have version {running}." : null;
        Say(headline, string.Join(" ", new[] { having, detail }.OfType<string>()));

        NotesLink.NavigateUri = new Uri(release.PageUrl);
        NotesLink.IsVisible = true;

        var highlights = ReleaseHighlights.Parse(release.Notes);
        Highlights.Show(highlights);
        HighlightsScroller.IsVisible = highlights.Count > 0;
    }

    private void Say(string headline, string? detail)
    {
        HeadlineLabel.Text = headline;
        DetailLabel.Text = detail;
        DetailLabel.IsVisible = !string.IsNullOrEmpty(detail);
    }

    private async void Update_Click(object? sender, RoutedEventArgs e)
    {
        UpdateButton.IsVisible = DownloadButton.IsVisible = SkipButton.IsVisible = false;
        CloseButton.Content = "Cancel";
        CloseButton.Focus(); // The button that had it is gone.
        try
        {
            if (_ready is null)
            {
                Say($"Downloading PolyTerm {_release!.Version}…", null);
                AutomationProperties.SetName(Progress, "Downloading the update");
                Progress.IsIndeterminate = true;
                Progress.IsVisible = true;
                var update = await _updater!.DownloadAsync(_release, new Progress<DownloadProgress>(ShowProgress), _closed);
                if (_closed.IsCancellationRequested)
                {
                    update.Dispose();
                    return;
                }
                _ready = update;
            }
            HideProgress();
            Say($"PolyTerm {_ready.Version} is ready to install", "PolyTerm will close, install it and start again.");

            if (!await MayCloseAsync())
            {
                if (_closed.IsCancellationRequested) return;
                UpdateButton.Content = "Update";
                UpdateButton.IsVisible = true;
                CloseButton.Content = "Close";
                return;
            }
            if (_closed.IsCancellationRequested) return;

            Say($"Installing PolyTerm {_ready.Version}…", null);
            Progress.IsIndeterminate = true;
            Progress.IsVisible = true;
            AutomationProperties.SetName(Progress, "Installing the update");
            CloseButton.IsEnabled = false;
            _installing = true;
            await _updater!.InstallAsync(_ready, _closed);
            _ready = null; // The installer deletes it.
            _installing = false;
            Quit();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window was closed.
        }
        catch (Exception ex)
        {
            _installing = false;
            if (_closed.IsCancellationRequested) return;
            HideProgress();
            Say("PolyTerm couldn't be updated", ex.Message);
            // Not the download page for one that failed a check: it has the same files.
            var refused = ex is UpdateException { CanTryAgain: false };
            UpdateButton.Content = "Try Again";
            UpdateButton.IsVisible = DownloadButton.IsVisible = !refused;
            CloseButton.Content = "Close";
            CloseButton.IsEnabled = true;
        }
    }

    /// <summary>Asks before ending sessions. With none open there's nothing to ask, as choosing Update was the answer.</summary>
    private async Task<bool> MayCloseAsync()
    {
        var sessions = OpenSessions();
        if (sessions == 0) return true;
        var message = sessions == 1
            ? "PolyTerm has to close to install the update. 1 open session will be disconnected."
            : $"PolyTerm has to close to install the update. {sessions} open sessions will be disconnected.";
        return await new ConfirmDialog("Update PolyTerm", message, "Close and Update", destructive: false).ShowDialog<bool>(this);
    }

    private void HideProgress() => Progress.IsVisible = ProgressLabel.IsVisible = false;

    private void ShowProgress(DownloadProgress progress)
    {
        // One can still arrive after the download has ended.
        if (_ready is not null || !Progress.IsVisible) return;
        const double mb = 1_000_000;
        ProgressLabel.IsVisible = true;
        Progress.IsIndeterminate = progress.Total is null;
        if (progress.Total is { } total)
        {
            Progress.Value = 100.0 * progress.Done / total;
            ProgressLabel.Text = $"{progress.Done / mb:F0} of {total / mb:F0} MB";
        }
        else
            ProgressLabel.Text = $"{progress.Done / mb:F0} MB";
    }

    private async void Download_Click(object? sender, RoutedEventArgs e)
    {
        if (await TryOpenAsync(_release!.PageUrl))
            Close();
        else
            Say(HeadlineLabel.Text!, $"PolyTerm couldn't open your web browser. The page is {_release.PageUrl}");
    }

    private async Task<bool> TryOpenAsync(string page)
    {
        try
        {
            return await OpenPage(new Uri(page));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void Skip_Click(object? sender, RoutedEventArgs e)
    {
        _checker!.Skip(_release!);
        Close();
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
