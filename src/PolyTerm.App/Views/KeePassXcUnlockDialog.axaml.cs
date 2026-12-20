using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Vault.KeePassXc;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Views;

/// <summary>
/// Has KeePassXC show its unlock window and waits for the database to be unlocked there (issue #656). PolyTerm never
/// sees what unlocks it. Closes with <c>true</c> once it's unlocked, and straight away if it already is.
/// </summary>
public sealed partial class KeePassXcUnlockDialog : Window
{
    private readonly KeePassXcEndpoint _endpoint = null!; // set by the real (non-XAML-loader) constructor below
    private readonly ILogger<KeePassXcClient> _logger = null!;
    private CancellationTokenSource? _attempt;

    public KeePassXcUnlockDialog() => InitializeComponent();

    public KeePassXcUnlockDialog(KeePassXcEndpoint endpoint, ILogger<KeePassXcClient> logger) : this()
    {
        _endpoint = endpoint;
        _logger = logger;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await WaitForUnlockAsync().ConfigureAwait(true);
    }

    /// <summary>One attempt. Never throws: it's called from event handlers.</summary>
    private async Task WaitForUnlockAsync()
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

            // Subscribed before asking, so an unlock straight after the question isn't missed.
            var unlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.LockChanged += locked =>
            {
                if (!locked) unlocked.TrySetResult();
            };
            client.Disconnected += () => unlocked.TrySetException(new KeePassXcNotRunningException());

            try
            {
                KeePassXcForeground.Allow();
                await client.GetDatabaseHashAsync(triggerUnlock: true, ct).ConfigureAwait(true);
            }
            catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.DatabaseNotOpened)
            {
                StatusText.Text = "Unlock your database in KeePassXC. PolyTerm carries on once it's unlocked.";
                await unlocked.Task.WaitAsync(ct).ConfigureAwait(true);
            }

            Close(true);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The dialog was closed.
        }
        catch (KeePassXcNotRunningException)
        {
            Fail("Could not reach KeePassXC.", "Start KeePassXC, then click Try Again.");
        }
        catch (Exception ex)
        {
            Fail("Could not ask KeePassXC to unlock.", $"{ex.Message} Click Try Again to start over.");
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

    private async void Retry_Click(object? sender, RoutedEventArgs e) => await WaitForUnlockAsync().ConfigureAwait(true);

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    protected override void OnClosed(EventArgs e)
    {
        _attempt?.Cancel();
        base.OnClosed(e);
    }
}
