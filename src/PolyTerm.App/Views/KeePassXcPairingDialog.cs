using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Views;

/// <summary>
/// Pairs PolyTerm with the database KeePassXC has in front (issue #655). Opening it makes KeePassXC ask the user to
/// name the new connection, so there's nothing to type here. Closes with <c>true</c> once the pairing is saved.
/// Closing it first stops waiting; KeePassXC's own question stays up, and answering it then does nothing.
/// </summary>
public sealed class KeePassXcPairingDialog : KeePassXcDialog
{
    private readonly KeePassXcPairingStore _pairings;

    public KeePassXcPairingDialog(KeePassXcEndpoint endpoint, KeePassXcPairingStore pairings,
        ILogger<KeePassXcClient> logger) : base(endpoint, logger)
    {
        _pairings = pairings;
        Title = "Pair with KeePassXC";
        Width = 460;
    }

    protected override async Task AskAsync(KeePassXcClient client, CancellationToken ct)
    {
        await client.GetDatabaseHashAsync(ct: ct).ConfigureAwait(true); // says so if it's locked, before asking

        StatusText.Text = "KeePassXC is asking about a new connection. There, give it a name, such as PolyTerm, " +
            "and choose Save and allow access.";
        var association = await client.AssociateAsync(ct).ConfigureAwait(true);

        // Asked again: another database can have been brought to the front meanwhile.
        var hash = await client.GetDatabaseHashAsync(ct: ct).ConfigureAwait(true);
        await _pairings.SaveAsync(hash, association, ct).ConfigureAwait(true);
    }

    protected override (string Status, string Advice) Explain(Exception ex) => ex switch
    {
        KeePassXcNotRunningException => ("Could not reach KeePassXC.",
            $"Start KeePassXC and turn on {KeePassXcEndpoint.SettingsMenu} → Browser Integration → Enable browser integration, " +
            "then click Try Again."),
        KeePassXcException { ErrorCode: KeePassXcError.DatabaseNotOpened } =>
            ("KeePassXC's database is locked.", "Unlock it in KeePassXC, then click Try Again."),
        KeePassXcException { ErrorCode: KeePassXcError.ActionCancelledOrDenied } =>
            ("Pairing was cancelled in KeePassXC.", "Click Try Again to be asked again."),
        _ => ("Could not pair.", $"{ex.Message} Click Try Again to start over."),
    };
}
