using System.Globalization;
using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Vault;

/// <summary>
/// KeePass while it's this run's vault. Its state is only known by asking KeePassRPC, which the status monitor does
/// through <see cref="CheckAsync"/>; there's no background timer (decided 2026-12-03).
/// </summary>
internal sealed class KeePassActiveVault : ActiveVault
{
    public static VaultAction Pair { get; } = new("keepass.pair", "Pair with KeePass…");
    public static VaultAction ForgetPairing { get; } = new("keepass.forgetPairing", "Forget Pairing");

    private readonly int _port;
    private readonly Func<CancellationToken, Task<KeePassStatus>> _check;
    private readonly KeePassPairingStore? _pairingStore;
    private readonly ILogger<KeePassRpcClient> _clientLogger;

    private KeePassStatus? _last;
    private DateTimeOffset? _checkedAt;

    /// <param name="port">The KeePassRPC port this run uses.</param>
    /// <param name="check">Checks KeePassRPC on that port.</param>
    /// <param name="pairingStore">Where pairing keeps its key.</param>
    /// <param name="clientLogger">For the pairing dialog's client.</param>
    public KeePassActiveVault(int port, Func<CancellationToken, Task<KeePassStatus>> check,
        KeePassPairingStore? pairingStore = null, ILogger<KeePassRpcClient>? clientLogger = null)
    {
        _port = port;
        _check = check;
        _pairingStore = pairingStore;
        _clientLogger = clientLogger ?? NullLogger<KeePassRpcClient>.Instance;
    }

    public override VaultDefinition Definition => KeePassVault.Instance;

    public override VaultStatus Describe(DateTimeOffset now) => Describe(_last, _port, _checkedAt);

    /// <summary>What the status bar item shows after <paramref name="last"/>.</summary>
    /// <param name="last">The last check, or null before the first one finishes.</param>
    /// <param name="port">The port this run uses.</param>
    /// <param name="checkedAt">When that check finished.</param>
    internal static VaultStatus Describe(KeePassStatus? last, int port, DateTimeOffset? checkedAt)
    {
        var lines = new List<string>
        {
            $"KeePass through KeePassRPC on port {(last?.Port ?? port).ToString(CultureInfo.InvariantCulture)}",
        };
        VaultStatus status;
        switch (last?.State)
        {
            case null:
                lines.Add("Checking whether KeePass is running…");
                status = new VaultStatus("KeePass: Checking…", VaultSeverity.Neutral, VaultStatusDescriber.LockedIcon, "",
                    VaultAction.OpenVaultProvider, [VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.NotPaired:
                lines.Add("PolyTerm isn't paired with KeePass yet. Pairing needs KeePass running, and shows a code there.");
                status = new VaultStatus("KeePass: Not paired", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    Pair,
                    [Pair, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.NotRunning:
                lines.Add("Nothing answered. Is KeePass running, with the KeePassRPC plugin on this port?");
                if (last.Error is { Length: > 0 } error) lines.Add(error);
                status = new VaultStatus("KeePass: Not running", VaultSeverity.Danger, VaultStatusDescriber.ProblemIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.PairingRejected:
                lines.Add("KeePass rejected PolyTerm's pairing; it may have been revoked in KeePass. Pair again.");
                status = new VaultStatus("KeePass: Pairing rejected", VaultSeverity.Danger, VaultStatusDescriber.ProblemIcon, "",
                    Pair,
                    [Pair, ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.DatabaseLocked:
                lines.Add("KeePass is running, but no database is open, or it's locked. Unlock it in KeePass.");
                status = new VaultStatus("KeePass: Locked", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            default:
                lines.Add($"Connected to the database {last.DatabaseName}.");
                status = new VaultStatus("KeePass: Connected", VaultSeverity.Success, VaultStatusDescriber.UnlockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
        }

        return status with { Tooltip = VaultStatusDescriber.Tooltip(lines, last is null ? null : checkedAt) };
    }

    public override Task<VaultCheckResult> CheckAsync(CancellationToken ct) => LookAsync(ct);

    private async Task<VaultCheckResult> LookAsync(CancellationToken ct)
    {
        KeePassStatus found;
        try
        {
            found = await _check(ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            found = new KeePassStatus(KeePassConnectionState.NotRunning, _port, Error: ex.Message);
        }

        return checkedAt =>
        {
            var before = _last;
            _last = found;
            _checkedAt = checkedAt;
            return before is null ? null : ChangeNotice(before.State, found.State);
        };
    }

    /// <summary>
    /// The status-bar notice for a change a check found (issue #488), or null when the state didn't change. Changes
    /// to or from <see cref="KeePassConnectionState.NotPaired"/> get none: pairing is PolyTerm's own setting, so only
    /// the user changes it.
    /// </summary>
    internal static string? ChangeNotice(KeePassConnectionState before, KeePassConnectionState after)
    {
        if (before == after || before == KeePassConnectionState.NotPaired || after == KeePassConnectionState.NotPaired)
            return null;

        return after switch
        {
            KeePassConnectionState.NotRunning => "KeePass stopped responding",
            KeePassConnectionState.PairingRejected => "KeePass rejected PolyTerm's pairing. Pair again to use KeePass.",
            KeePassConnectionState.DatabaseLocked => before == KeePassConnectionState.NotRunning
                ? "KeePass is responding again, but its database is locked"
                : "KeePass database locked",
            _ => before switch
            {
                KeePassConnectionState.NotRunning => "KeePass is responding again",
                KeePassConnectionState.DatabaseLocked => "KeePass database unlocked",
                _ => "KeePass connected",
            },
        };
    }

    public override async Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice)
    {
        if (_pairingStore is null) return false;
        if (action == Pair)
            return await new KeePassPairingDialog(_port, _pairingStore, _clientLogger).ShowDialog<bool>(owner).ConfigureAwait(true);
        if (action != ForgetPairing) return false;

        await _pairingStore.RemoveAsync().ConfigureAwait(true);
        notice("KeePass pairing forgotten. Pair again to use KeePass.");
        return true;
    }

    /// <summary>
    /// Pairing is offered where that's the problem; a KeePass that isn't running or has no open database is the
    /// user's to fix, so those only offer Retry. KeePass is checked again first, so one fixed meanwhile answers true
    /// without asking.
    /// </summary>
    public override async Task<bool> FixAsync(
        VaultUnavailableException problem, Func<VaultAction, Task<bool>> run, Func<string, Task<bool>> askRetry)
    {
        var found = await _check(CancellationToken.None).ConfigureAwait(true);
        if (found.State == KeePassConnectionState.Connected) return true;
        if (found.State is KeePassConnectionState.NotPaired or KeePassConnectionState.PairingRejected)
            return await run(Pair).ConfigureAwait(true);

        return await askRetry(RetryPrompt(found.State, _port) ?? problem.Message).ConfigureAwait(true);
    }

    /// <summary>
    /// What a connect asks when KeePass can't supply its credential and PolyTerm can't fix that itself (issue #490):
    /// KeePass isn't running, or has no open database. Null for the other states, which have their own dialog or none.
    /// </summary>
    internal static string? RetryPrompt(KeePassConnectionState state, int port) => state switch
    {
        KeePassConnectionState.NotRunning =>
            $"KeePass isn't answering on port {port}. Start KeePass, with the KeePassRPC plugin installed, and unlock its database. Then choose Retry.",
        KeePassConnectionState.DatabaseLocked =>
            "KeePass has no open database. Open or unlock it in KeePass, then choose Retry.",
        _ => null,
    };
}
