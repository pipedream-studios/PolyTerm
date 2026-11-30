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
    public async Task<HostKeyChangeChoice> AskAsync(HostKeyChangeInfo info, CancellationToken ct = default)
    {
        // InvokeAsync<Task<T>> flattens the inner task, so this awaits the dialog closing.
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            return owner is null
                ? Task.FromResult(HostKeyChangeChoice.Disconnect)
                : ShowAsync(new HostKeyChangeDialog(info), owner, ct);
        }).ConfigureAwait(false);
    }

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
