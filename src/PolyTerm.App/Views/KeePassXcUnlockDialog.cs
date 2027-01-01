using Microsoft.Extensions.Logging;
using PolyTerm.App.Vault.KeePassXc;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Views;

/// <summary>
/// Has KeePassXC show its unlock window and waits for the database to be unlocked there (issue #656). PolyTerm never
/// sees what unlocks it. Closes with <c>true</c> once it's unlocked, and straight away if it already is.
/// </summary>
public sealed class KeePassXcUnlockDialog : KeePassXcDialog
{
    public KeePassXcUnlockDialog(KeePassXcEndpoint endpoint, ILogger<KeePassXcClient> logger) : base(endpoint, logger)
    {
        Title = "Unlock KeePassXC";
        Width = 420;
    }

    protected override async Task AskAsync(KeePassXcClient client, CancellationToken ct)
    {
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
    }

    protected override (string Status, string Advice) Explain(Exception ex) => ex is KeePassXcNotRunningException
        ? ("Could not reach KeePassXC.", "Start KeePassXC, then click Try Again.")
        : ("Could not ask KeePassXC to unlock.", $"{ex.Message}Click Try Again to start over.");
}
