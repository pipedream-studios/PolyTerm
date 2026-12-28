using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using PolyTerm.App.Views;
using PolyTerm.Engine;

namespace PolyTerm.App;

/// <summary>
/// GUI implementation of <see cref="IHostKeyChangePrompt"/>: shows <see cref="HostKeyChangeDialog"/> on the UI
/// thread and awaits the user's choice. Fails closed (disconnect) when there is no main window to own the dialog.
/// </summary>
internal sealed class HostKeyChangePromptService : IHostKeyChangePrompt
{
    private readonly ConnectPromptQueue _promptQueue;
    private readonly Func<HostKeyChangeInfo, CancellationToken, Task<HostKeyChangeChoice>> _show;

    public HostKeyChangePromptService(ConnectPromptQueue? promptQueue = null)
        : this(ShowInMainWindowAsync, promptQueue) { }

    internal HostKeyChangePromptService(
        Func<HostKeyChangeInfo, CancellationToken, Task<HostKeyChangeChoice>> show,
        ConnectPromptQueue? promptQueue = null)
    {
        _show        = show;
        _promptQueue = promptQueue ?? new ConnectPromptQueue();
    }

    public async Task<HostKeyChangeChoice> AskAsync(HostKeyChangeInfo info, CancellationToken ct = default)
    {
        try
        {
            return await _promptQueue.RunAsync(() => _show(info, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return HostKeyChangeChoice.Disconnect;
        }
    }

    private static Task<HostKeyChangeChoice> ShowInMainWindowAsync(HostKeyChangeInfo info, CancellationToken ct) =>
        // InvokeAsync<Task<T>> flattens the inner task, so this awaits the dialog closing.
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            return owner is null
                ? Task.FromResult(HostKeyChangeChoice.Disconnect)
                : ShowAsync(new HostKeyChangeDialog(info), owner, ct);
        });

    /// <summary>
    /// Shows <paramref name="dialog"/> until it's answered, closing it as Disconnect if
    /// <paramref name="ct"/> is cancelled: the connect it's asking about has been given up. UI thread only.
    /// </summary>
    internal static async Task<HostKeyChangeChoice> ShowAsync(HostKeyChangeDialog dialog, Window owner,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return HostKeyChangeChoice.Disconnect;

        var answer = dialog.ShowDialog<HostKeyChangeChoice>(owner);
        // Cancelled from any thread, so the close is posted to the UI's.
        using var withdraw = ct.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(HostKeyChangeChoice.Disconnect)));
        var choice = await answer;
        return ct.IsCancellationRequested ? HostKeyChangeChoice.Disconnect : choice;
    }
}
