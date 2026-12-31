using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Views;

/// <summary>
/// Asks a running KeePassXC for something as soon as it opens, says how that is going, and offers to try again if it
/// fails. Closes with <c>true</c> once <see cref="AskAsync"/> has finished. Closing it first cancels that.
/// </summary>
public partial class KeePassXcDialog : Window
{
    private readonly KeePassXcEndpoint _endpoint = null!; // set by the real (non-XAML-loader) constructor below
    private readonly ILogger<KeePassXcClient> _logger = null!;
    private CancellationTokenSource? _attempt;

    public KeePassXcDialog() => InitializeComponent();

    protected KeePassXcDialog(KeePassXcEndpoint endpoint, ILogger<KeePassXcClient> logger) : this()
    {
        _endpoint = endpoint;
        _logger = logger;
    }

    /// <summary>What the dialog is for. Throws if it didn't work out, and <see cref="Explain"/> then says why.</summary>
    protected virtual Task AskAsync(KeePassXcClient client, CancellationToken ct) => Task.CompletedTask;

    /// <summary>What to show for an attempt that failed with <paramref name="ex"/>: what went wrong, and what to do about it.</summary>
    protected virtual (string Status, string Advice) Explain(Exception ex) => (ex.Message, "");

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await TryAsync().ConfigureAwait(true);
    }

    /// <summary>One attempt. Never throws: it's called from event handlers.</summary>
    private async Task TryAsync()
    {
        StatusText.Text = "Connecting to KeePassXC…";
        ErrorText.IsVisible = false;
        RetryButton.IsVisible = false;

        using var attempt = new CancellationTokenSource();
        _attempt = attempt;
        var ct = attempt.Token;
        try
        {
            await using var client = await KeePassXcClient.ConnectAsync(_endpoint, _logger, ct).ConfigureAwait(true);
            await AskAsync(client, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            Close(true);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The dialog was closed.
        }
        catch (Exception ex)
        {
            (StatusText.Text, ErrorText.Text) = Explain(ex);
            ErrorText.IsVisible = true;
            RetryButton.IsVisible = true;
        }
        finally
        {
            _attempt = null;
        }
    }

    private async void Retry_Click(object? sender, RoutedEventArgs e) => await TryAsync().ConfigureAwait(true);

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    protected override void OnClosed(EventArgs e)
    {
        _attempt?.Cancel();
        base.OnClosed(e);
    }
}
