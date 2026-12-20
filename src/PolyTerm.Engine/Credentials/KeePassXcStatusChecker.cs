using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Storage;

namespace PolyTerm.Engine.Credentials;

/// <summary>Whether PolyTerm can use KeePassXC just now.</summary>
public enum KeePassXcConnectionState
{
    /// <summary>No pairing, or none for the database open now.</summary>
    NotPaired,

    /// <summary>Nothing answered.</summary>
    NotRunning,

    Locked,

    /// <summary>The database turned down the saved pairing.</summary>
    PairingRejected,

    Connected,
}

/// <summary>What a check found.</summary>
/// <param name="State">The state.</param>
/// <param name="Pairing">The name of the connection in KeePassXC, when connected.</param>
/// <param name="Detail">Why it isn't usable, in words for the user.</param>
public sealed record KeePassXcStatus(KeePassXcConnectionState State, string? Pairing = null, string? Detail = null);

/// <summary>Asks KeePassXC whether it's usable, for the status bar and Vault Provider (issue #655).</summary>
public sealed class KeePassXcStatusChecker
{
    private readonly KeePassXcPairingStore _pairings;
    private readonly ILogger<KeePassXcClient> _clientLogger;

    public KeePassXcStatusChecker(KeePassXcPairingStore pairings, ILogger<KeePassXcClient> clientLogger)
    {
        _pairings = pairings;
        _clientLogger = clientLogger;
    }

    /// <summary>Checks KeePassXC at <paramref name="endpoint"/>. Never throws, except for cancellation.</summary>
    public async Task<KeePassXcStatus> CheckAsync(KeePassXcEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            return await KeePassXcSession.RunAsync(endpoint, _pairings, _clientLogger,
                s => Task.FromResult(new KeePassXcStatus(KeePassXcConnectionState.Connected, s.Association.Id)), ct)
                .ConfigureAwait(false);
        }
        catch (VaultUnavailableException ex)
        {
            var state = ex.Problem switch
            {
                VaultProblem.NotPaired => KeePassXcConnectionState.NotPaired,
                VaultProblem.Locked => KeePassXcConnectionState.Locked,
                VaultProblem.PairingRejected => KeePassXcConnectionState.PairingRejected,
                _ => KeePassXcConnectionState.NotRunning,
            };
            return new KeePassXcStatus(state, Detail: ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _clientLogger.LogDebug(ex, "KeePassXC status check failed.");
            return new KeePassXcStatus(KeePassXcConnectionState.NotRunning, Detail: ex.Message);
        }
    }
}
