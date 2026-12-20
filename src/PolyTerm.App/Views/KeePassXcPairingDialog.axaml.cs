using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Views;

/// <summary>
/// Pairs PolyTerm with the database KeePassXC has in front (issue #655). Opening it makes KeePassXC ask the user to
/// name the new connection, so there's nothing to type here. Closes with <c>true</c> once the pairing is saved.
/// Closing it first stops waiting; KeePassXC's own question stays up, and answering it then does nothing.
/// </summary>
public sealed partial class KeePassXcPairingDialog : Window
{
    private readonly KeePassXcEndpoint _endpoint = null!; // set by the real (non-XAML-loader) constructor below
    private readonly KeePassXcPairingStore _pairings = null!;
    private readonly ILogger<KeePassXcClient> _logger = null!;
    private CancellationTokenSource? _attempt;

    public KeePassXcPairingDialog() => InitializeComponent();

    public KeePassXcPairingDialog(KeePassXcEndpoint endpoint, KeePassXcPairingStore pairings,
        ILogger<KeePassXcClient> logger) : this()
    {
        _endpoint = endpoint;
        _pairings = pairings;
        _logger = logger;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await PairAsync().ConfigureAwait(true);
    }

    /// <summary>One attempt. Never throws: it's called from event handlers.</summary>
    private async Task PairAsync()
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
            await client.GetDatabaseHashAsync(ct: ct).ConfigureAwait(true); // says so if it's locked, before asking

            StatusText.Text = "KeePassXC is asking about a new connection. There, give it a name, such as PolyTerm, " +
                "and choose Save and allow access.";
            var association = await client.AssociateAsync(ct).ConfigureAwait(true);

            // Asked again: another database can have been brought to the front meanwhile.
            var hash = await client.GetDatabaseHashAsync(ct: ct).ConfigureAwait(true);
            await _pairings.SaveAsync(hash, association, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            Close(true);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The dialog was closed.
        }
        catch (KeePassXcNotRunningException)
        {
            Fail("Could not reach KeePassXC.",
                $"Start KeePassXC and turn on {KeePassXcEndpoint.SettingsMenu} → Browser Integration → Enable browser integration, " +
                "then click Try Again.");
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.DatabaseNotOpened)
        {
            Fail("KeePassXC's database is locked.", "Unlock it in KeePassXC, then click Try Again.");
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.ActionCancelledOrDenied)
        {
            Fail("Pairing was cancelled in KeePassXC.", "Click Try Again to be asked again.");
        }
        catch (Exception ex)
        {
            Fail("Could not pair.", $"{ex.Message} Click Try Again to start over.");
        }
        finally
        {
            _attempt = null;
        }
    }

    private void Fail(string status, string error)
    {
        StatusText.Text = status;
        ErrorText.Text = error;
        ErrorText.IsVisible = true;
        RetryButton.IsVisible = true;
    }

    private async void Retry_Click(object? sender, RoutedEventArgs e) => await PairAsync().ConfigureAwait(true);

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    protected override void OnClosed(EventArgs e)
    {
        _attempt?.Cancel();
        base.OnClosed(e);
    }
}
