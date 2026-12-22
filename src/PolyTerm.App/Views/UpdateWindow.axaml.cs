using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.Updates;

namespace PolyTerm.App.Views;

/// <summary>
/// Checks for a newer PolyTerm and says what it found, or shows a release that the check at start-up found
/// (issue #687).
/// </summary>
public sealed partial class UpdateWindow : Window
{
    private readonly UpdateChecker? _checker;
    /// <summary>Cancelled when the window closes.</summary>
    private readonly CancellationToken _closed;
    private LatestRelease? _release;

    /// <summary>Opens a web page, and says whether it could. Tests replace it.</summary>
    internal Func<Uri, Task<bool>> OpenPage { get; set; }

    /// <summary>For the XAML loader.</summary>
    public UpdateWindow()
    {
        InitializeComponent();
        OpenPage = Launcher.LaunchUriAsync;
        var closed = new CancellationTokenSource();
        _closed = closed.Token;
        Closed += (_, _) => closed.Cancel();
    }

    /// <param name="found">The release to show, or null to check for one when the window opens.</param>
    internal UpdateWindow(UpdateChecker checker, LatestRelease? found = null) : this()
    {
        _checker = checker;
        if (found is not null)
        {
            Show(new UpdateCheckResult.Available(found));
            return;
        }
        HeadlineLabel.Text = "Checking for updates…";
        DetailLabel.IsVisible = false;
        Opened += async (_, _) => await CheckAsync();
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
                ShowRelease(release, $"PolyTerm {release.Version} is available", _checker!.Package?.Advice);
                // A package's files come from its package manager, not from the download page.
                DownloadButton.IsVisible = _checker.Package is null;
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
