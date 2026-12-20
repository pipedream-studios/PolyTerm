using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Storage;

namespace PolyTerm.Engine.Credentials;

/// <summary>A connection to KeePassXC that the database in front has accepted as PolyTerm (issue #655).</summary>
internal sealed class KeePassXcSession : IAsyncDisposable
{
    private KeePassXcSession(KeePassXcClient client, KeePassXcAssociation association)
    {
        Client = client;
        Association = association;
    }

    public KeePassXcClient Client { get; }

    public KeePassXcAssociation Association { get; }

    public ValueTask DisposeAsync() => Client.DisposeAsync();

    /// <summary>
    /// Connects, opens a session and runs <paramref name="use"/> in it. Whatever makes KeePassXC unusable, at any
    /// point, is thrown as a <see cref="VaultUnavailableException"/>.
    /// </summary>
    public static async Task<T> RunAsync<T>(
        KeePassXcEndpoint endpoint, KeePassXcPairingStore pairings, ILogger<KeePassXcClient> logger,
        Func<KeePassXcSession, Task<T>> use, CancellationToken ct)
    {
        if (!await pairings.AnyAsync(ct).ConfigureAwait(false))
            throw new VaultUnavailableException(VaultProblem.NotPaired,
                "PolyTerm isn't paired with KeePassXC: pair with it in Vault Provider first.");

        try
        {
            await using var session = await OpenAsync(endpoint, pairings, logger, ct).ConfigureAwait(false);
            return await use(session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KeePassXcNotRunningException or KeePassXcConnectionLostException)
        {
            throw new VaultUnavailableException(VaultProblem.NotRunning,
                "KeePassXC isn't answering: start it, and turn on browser integration.", ex);
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.DatabaseNotOpened)
        {
            throw new VaultUnavailableException(VaultProblem.Locked,
                "KeePassXC's database is locked: unlock it in KeePassXC.", ex);
        }
    }

    private static async Task<KeePassXcSession> OpenAsync(
        KeePassXcEndpoint endpoint, KeePassXcPairingStore pairings, ILogger<KeePassXcClient> logger, CancellationToken ct)
    {
        var client = await KeePassXcClient.ConnectAsync(endpoint, logger, ct).ConfigureAwait(false);
        try
        {
            var hash = await client.GetDatabaseHashAsync(ct: ct).ConfigureAwait(false);
            var association = await pairings.FindAsync(hash, ct).ConfigureAwait(false)
                ?? throw new VaultUnavailableException(VaultProblem.NotPaired,
                    "PolyTerm isn't paired with the database open in KeePassXC: pair with it in Vault Provider, or open the database you paired.");
            if (!await client.TestAssociateAsync(association, ct).ConfigureAwait(false))
                throw new VaultUnavailableException(VaultProblem.PairingRejected,
                    "KeePassXC no longer accepts PolyTerm's pairing: it may have been removed from the database. Pair again.");
            return new KeePassXcSession(client, association);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
