using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Actions;
using PolyTerm.App.Updates;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's part in updating PolyTerm: the checks at start-up and while it's open, the status bar's notice,
/// the update window, and removing the PolyTerm that's installed for everyone.
/// </summary>
/// <param name="window">The main window, which every dialog here opens over.</param>
/// <param name="updateNotice">The status bar's notice.</param>
/// <param name="actions">The window's actions now, or null if it has no view model yet. They show the state of the settings here.</param>
/// <param name="runAction">Runs something the window does and reports a failure: <see cref="MainWindow"/>'s own.</param>
/// <param name="quitting">Counts the open sessions, and quits for an update.</param>
internal sealed class WindowUpdates(
    Window window, Button updateNotice, Func<ActionRegistry?> actions, Action<Func<Task>, string> runAction, WindowQuitting quitting)
{
    /// <summary>Null when the window is used without the app's services, as some tests do.</summary>
    private static UpdateChecker? Updates => App.Services?.GetService<UpdateChecker>();

    // An update the check at start-up found. That window doesn't block the main one.
    private UpdateWindow? _foundUpdate;
    // What the status bar's notice is about (issue #843), with what found it.
    private (UpdateChecker Updates, LatestRelease Release)? _updateNotice;
    // The last version the user was told about in this run, by a check or by asking. They aren't told about it again.
    private ReleaseVersion? _mentionedUpdate;

    /// <summary>Help → Check for Updates (issue #687).</summary>
    internal async Task CheckForUpdatesAsync()
    {
        if (Updates is not { } updates) return;
        if (_foundUpdate is { } open)
        {
            open.Activate();
            return;
        }
        await ShowUpdateWindowAsync(MakeUpdateWindow(updates));
    }

    /// <summary>Shows a window the user asked for. What it offers then needs no notice.</summary>
    internal async Task ShowUpdateWindowAsync(UpdateWindow update)
    {
        await update.ShowDialog(window);
        if (update.Offered is not { } release) return;
        _mentionedUpdate = release.Version;
        if (_updateNotice is { } notice && !notice.Release.Version.IsNewerThan(release.Version)) HideUpdateNotice();
    }

    /// <summary>Says in the status bar that there's a newer version, without getting in the way of a session (issue #843).</summary>
    private void ShowUpdateNotice(UpdateChecker updates, LatestRelease release)
    {
        if (release.Version == _mentionedUpdate) return;
        _mentionedUpdate = release.Version;
        _updateNotice = (updates, release);
        updateNotice.Content = $"PolyTerm {release.Version} is available";
        updateNotice.IsVisible = true;
    }

    private void HideUpdateNotice()
    {
        _updateNotice = null;
        updateNotice.IsVisible = false;
    }

    /// <summary>The notice was clicked.</summary>
    internal async Task OpenUpdateNoticeAsync()
    {
        if (_updateNotice is not { } notice) return;
        if (_foundUpdate is { } open)
        {
            // It's about an older version, and may be downloading it. The notice stays for afterwards.
            open.Activate();
            return;
        }
        HideUpdateNotice();
        await ShowUpdateWindowAsync(MakeUpdateWindow(notice.Updates, notice.Release));
        // The click took the focus from the session, and the notice that had it is gone.
        Dispatcher.UIThread.Post(() => WindowFocus.FocusActiveSurface(window), DispatcherPriority.Input);
    }

    private UpdateWindow MakeUpdateWindow(UpdateChecker updates, LatestRelease? found = null) =>
        new(updates, found, App.Services?.GetService<Updater>())
        {
            OpenSessions = quitting.OpenSessions,
            Quit = quitting.QuitForUpdate,
        };

    /// <summary>Help → Check for Updates Automatically.</summary>
    internal void ToggleAutomaticUpdateChecks()
    {
        if (Updates is not { } updates) return;
        updates.ChecksAutomatically = !updates.ChecksAutomatically;
        ShowAutomaticUpdateChecks();
    }

    /// <summary>Brings that menu item up to date with the setting.</summary>
    internal void ShowAutomaticUpdateChecks() =>
        actions()?.SetAutomaticUpdateChecks(Updates is { AutomaticChecksPossible: true } updates ? updates.ChecksAutomatically : null);

    /// <summary>Asks the first-launch question if it hasn't been answered, then checks at start-up (issue #687) and while PolyTerm is open (issue #843).</summary>
    /// <param name="failure">Why the update PolyTerm closed for wasn't installed, to say so first (issue #691). Null otherwise.</param>
    internal void StartUpdateChecks(UpdateChecker updates, string? failure, CancellationToken cancel) =>
        runAction(async () =>
        {
            await CheckForUpdatesAtStartUpAsync(updates, cancel, failure: failure);
            await KeepCheckingForUpdatesAsync(updates, cancel);
        }, "Checking for updates");

    /// <param name="wait">See <see cref="UpdateChecker.KeepCheckingAsync"/>.</param>
    internal Task KeepCheckingForUpdatesAsync(
        UpdateChecker updates, CancellationToken cancel, Func<TimeSpan, CancellationToken, Task>? wait = null) =>
        updates.KeepCheckingAsync(release => ShowUpdateNotice(updates, release), cancel, wait);

    /// <param name="delay">Null for <see cref="UpdateChecker.StartUpDelay"/>.</param>
    internal async Task CheckForUpdatesAtStartUpAsync(
        UpdateChecker updates, CancellationToken cancel, TimeSpan? delay = null, string? failure = null)
    {
        if (failure is not null) await UpdateWindow.ForFailure(failure).ShowDialog(window);

        if (updates.ShouldAsk)
        {
            var question = new UpdateQuestionDialog();
            await question.ShowDialog(window);
            if (question.Answer is not { } answer) return;
            updates.ChecksAutomatically = answer;
            ShowAutomaticUpdateChecks();
        }

        await OfferToRemoveEveryoneCopyAsync(App.Settings, App.Settings.Save);

        if (await updates.CheckAtStartUpAsync(cancel, delay) is not { } release) return;

        // Not on top of a dialog the user is in the middle of.
        while (!cancel.IsCancellationRequested && window.OwnedWindows.FirstOrDefault(w => w.IsVisible) is { } busy)
        {
            var closed = new TaskCompletionSource();
            busy.Closed += (_, _) => closed.TrySetResult();
            await closed.Task.WaitAsync(cancel);
        }
        // They may have checked by hand in the meantime, and seen it.
        if (release.Version == _mentionedUpdate || cancel.IsCancellationRequested) return;

        // Not over a session, if they were that quick to open one.
        if (quitting.OpenSessions() > 0)
        {
            ShowUpdateNotice(updates, release);
            return;
        }

        _mentionedUpdate = release.Version;
        // It comes up by itself, so it mustn't take the keys from someone typing in a session.
        _foundUpdate = MakeUpdateWindow(updates, release);
        _foundUpdate.ShowActivated = false;
        _foundUpdate.Closed += (_, _) => _foundUpdate = null;
        _foundUpdate.Show(window);
    }

    /// <summary>The PolyTerm that's installed for everyone, beside this one. Null when there can't be one. Tests replace it.</summary>
    internal IEveryoneCopy? EveryoneCopy { get; set; } = App.Services?.GetService<IEveryoneCopy>();

    /// <summary>Offers, once, to remove the PolyTerm that's installed for everyone (issue #717). After that it's in the Help menu.</summary>
    internal async Task OfferToRemoveEveryoneCopyAsync(AppSettings settings, Action save)
    {
        if (EveryoneCopy is not { } copy || !await Task.Run(copy.IsInstalled)) return;
        actions()?.SetEveryoneCopy(true);
        if (settings.OfferedToRemoveEveryoneCopy) return;

        if (!await ShowRemoveEveryoneCopyAsync(copy)) return;
        settings.OfferedToRemoveEveryoneCopy = true;
        save();
    }

    /// <summary>Help → Remove the Copy for Everyone.</summary>
    internal Task RemoveEveryoneCopyAsync() => EveryoneCopy is { } copy ? ShowRemoveEveryoneCopyAsync(copy) : Task.CompletedTask;

    /// <summary>False if PolyTerm quit with the dialog still open.</summary>
    private async Task<bool> ShowRemoveEveryoneCopyAsync(IEveryoneCopy copy)
    {
        var dialog = new RemoveEveryoneCopyDialog(copy);
        await dialog.ShowDialog(window);
        if (dialog.Removed) actions()?.SetEveryoneCopy(false);
        return dialog.Answered;
    }
}
