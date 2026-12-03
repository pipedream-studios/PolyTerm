using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Storage;

namespace PolyTerm.Engine.Credentials;

/// <summary>What a <see cref="KeePassStatusChecker"/> check found (issue #487).</summary>
public enum KeePassConnectionState
{
    /// <summary>PolyTerm hasn't been paired with KeePassRPC.</summary>
    NotPaired,

    /// <summary>Nothing answered on the port: KeePass isn't running, or KeePassRPC isn't installed or uses another port.</summary>
    NotRunning,

    /// <summary>KeePassRPC answered but rejected the saved pairing, for example because it was revoked in KeePass.</summary>
    PairingRejected,

    /// <summary>Connected, but KeePass has no open database: none is open, or it's locked.</summary>
    DatabaseLocked,

    /// <summary>Connected, with a database open.</summary>
    Connected,
}

/// <summary>The result of one <see cref="KeePassStatusChecker.CheckAsync"/>.</summary>
/// <param name="State">What was found.</param>
/// <param name="Port">The KeePassRPC port checked.</param>
/// <param name="DatabaseName">The open database's name, when <see cref="State"/> is <see cref="KeePassConnectionState.Connected"/>.</param>
/// <param name="Error">Why the connection failed, when <see cref="State"/> is <see cref="KeePassConnectionState.NotRunning"/>.</param>
public sealed record KeePassStatus(KeePassConnectionState State, int Port, string? DatabaseName = null, string? Error = null);

/// <summary>
/// Checks KeePassRPC on a port with the saved pairing: one connection, a re-authentication with the saved key (no
/// prompt in KeePass), and one call for the database name. Shared by the status bar's vault item and the Vault
/// Provider window, which checks the port typed in it.
/// </summary>
public sealed class KeePassStatusChecker
{
    private readonly KeePassPairingStore _pairingStore;
    private readonly ILogger<KeePassRpcClient> _clientLogger;

    public KeePassStatusChecker(KeePassPairingStore pairingStore, ILogger<KeePassRpcClient> clientLogger)
    {
        _pairingStore = pairingStore;
        _clientLogger = clientLogger;
    }

    /// <summary>Checks KeePassRPC on <paramref name="port"/>. Never throws, except for cancellation.</summary>
    public async Task<KeePassStatus> CheckAsync(int port, CancellationToken ct = default)
    {
        var pairing = await _pairingStore.FindAsync(ct).ConfigureAwait(false);
        if (pairing is null) return new KeePassStatus(KeePassConnectionState.NotPaired, port);

        try
        {
            await using var client = new KeePassRpcClient(port, _clientLogger);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            if (!await client.AuthenticateAsync(pairing.ClientId, pairing.SharedKeyHex, ct).ConfigureAwait(false))
                return new KeePassStatus(KeePassConnectionState.PairingRejected, port);

            var name = await client.GetDatabaseNameAsync(pairing.SharedKeyHex, ct).ConfigureAwait(false);
            return name.Length == 0
                ? new KeePassStatus(KeePassConnectionState.DatabaseLocked, port)
                : new KeePassStatus(KeePassConnectionState.Connected, port, name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _clientLogger.LogDebug(ex, "KeePassRPC status check on port {Port} failed.", port);
            return new KeePassStatus(KeePassConnectionState.NotRunning, port, Error: ex.Message);
        }
    }
}
