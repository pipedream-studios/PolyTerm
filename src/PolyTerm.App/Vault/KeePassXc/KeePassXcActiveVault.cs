using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Vault;

/// <summary>
/// KeePassXC while it's this run's vault (issue #655). Its state is found by asking it, through
/// <see cref="CheckAsync"/>; following its lock messages is issue #656.
/// </summary>
internal sealed class KeePassXcActiveVault : ActiveVault
{
    public static VaultAction Pair { get; } = new("keepassxc.pair", "Pair with KeePassXC…");
    public static VaultAction ForgetPairing { get; } = new("keepassxc.forgetPairing", "Forget Pairing");

    private readonly KeePassXcEndpoint _endpoint;
    private readonly Func<CancellationToken, Task<KeePassXcStatus>> _check;
    private readonly KeePassXcPairingStore _pairings;
    private readonly ILogger<KeePassXcClient> _clientLogger;

    private KeePassXcStatus? _last;
    private DateTimeOffset? _checkedAt;

    /// <param name="endpoint">Where KeePassXC listens.</param>
    /// <param name="check">Checks KeePassXC there.</param>
    /// <param name="pairings">Where pairing keeps its keys.</param>
    /// <param name="clientLogger">For the pairing dialog's client.</param>
    public KeePassXcActiveVault(KeePassXcEndpoint endpoint, Func<CancellationToken, Task<KeePassXcStatus>> check,
        KeePassXcPairingStore pairings, ILogger<KeePassXcClient>? clientLogger = null)
    {
        _endpoint = endpoint;
        _check = check;
        _pairings = pairings;
        _clientLogger = clientLogger ?? NullLogger<KeePassXcClient>.Instance;
    }

    public override VaultDefinition Definition => KeePassXcVault.Instance;

    public override VaultStatus Describe(DateTimeOffset now) => Describe(_last, _checkedAt);

    /// <summary>What the status bar item shows after <paramref name="last"/>.</summary>
    /// <param name="last">The last check, or null before the first one finishes.</param>
    /// <param name="checkedAt">When that check finished.</param>
    internal static VaultStatus Describe(KeePassXcStatus? last, DateTimeOffset? checkedAt)
    {
        var lines = new List<string> { "KeePassXC through its browser integration" };
        VaultStatus status;
        switch (last?.State)
        {
            case null:
                lines.Add("Checking whether KeePassXC is running…");
                status = new VaultStatus("KeePassXC: Checking…", VaultSeverity.Neutral, VaultStatusDescriber.LockedIcon, "",
                    VaultAction.OpenVaultProvider, [VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassXcConnectionState.NotPaired:
                lines.Add(last.Detail ?? "PolyTerm isn't paired with KeePassXC.");
                status = new VaultStatus("KeePassXC: Not paired", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    Pair,
                    [Pair, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassXcConnectionState.NotRunning:
                lines.Add(last.Detail ?? "Nothing answered.");
                status = new VaultStatus("KeePassXC: Not running", VaultSeverity.Danger, VaultStatusDescriber.ProblemIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassXcConnectionState.PairingRejected:
                lines.Add(last.Detail ?? "KeePassXC rejected PolyTerm's pairing. Pair again.");
                status = new VaultStatus("KeePassXC: Pairing rejected", VaultSeverity.Danger, VaultStatusDescriber.ProblemIcon, "",
                    Pair,
                    [Pair, ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassXcConnectionState.Locked:
                lines.Add("KeePassXC's database is locked. Unlock it in KeePassXC.");
                status = new VaultStatus("KeePassXC: Locked", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            default:
                lines.Add($"Paired with the open database as {last.Pairing}.");
                status = new VaultStatus("KeePassXC: Connected", VaultSeverity.Success, VaultStatusDescriber.UnlockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
        }

        return status with { Tooltip = VaultStatusDescriber.Tooltip(lines, last is null ? null : checkedAt) };
    }

    public override Task<VaultCheckResult> CheckAsync(CancellationToken ct) => LookAsync(ct);

    private async Task<VaultCheckResult> LookAsync(CancellationToken ct)
    {
        var found = await _check(ct).ConfigureAwait(true);
        return checkedAt =>
        {
            _last = found;
            _checkedAt = checkedAt;
            return null;
        };
    }

    public override async Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice)
    {
        if (action == Pair)
            return await new KeePassXcPairingDialog(_endpoint, _pairings, _clientLogger).ShowDialog<bool>(owner).ConfigureAwait(true);
        if (action != ForgetPairing) return false;

        await _pairings.RemoveAllAsync().ConfigureAwait(true);
        notice("KeePassXC pairing forgotten. Pair again to use KeePassXC.");
        return true;
    }

    /// <summary>
    /// Pairing is offered where that's the problem; a KeePassXC that isn't running or is locked is the user's to fix,
    /// so those offer Retry. KeePassXC is checked again first, so one fixed meanwhile answers true without asking.
    /// </summary>
    public override async Task<bool> FixAsync(
        VaultUnavailableException problem, Func<VaultAction, Task<bool>> run, Func<string, Task<bool>> askRetry)
    {
        var found = await _check(CancellationToken.None).ConfigureAwait(true);
        return found.State switch
        {
            KeePassXcConnectionState.Connected => true,
            KeePassXcConnectionState.NotPaired or KeePassXcConnectionState.PairingRejected =>
                await run(Pair).ConfigureAwait(true),
            KeePassXcConnectionState.NotRunning => await askRetry(
                "KeePassXC isn't answering. Start it, turn on browser integration and unlock your database. Then choose Retry.")
                .ConfigureAwait(true),
            _ => await askRetry("KeePassXC's database is locked. Unlock it in KeePassXC, then choose Retry.")
                .ConfigureAwait(true),
        };
    }
}
