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
/// <see cref="CheckAsync"/>. It says when it locks, unlocks or quits (issue #656), which asks for another check; that
/// it has started is only found by the checks every vault gets.
/// </summary>
internal sealed class KeePassXcActiveVault : ActiveVault
{
    public static VaultAction Pair { get; } = new("keepassxc.pair", "Pair with KeePassXC…");
    public static VaultAction Unlock { get; } = new("keepassxc.unlock", "Unlock KeePassXC…");
    public static VaultAction ForgetPairing { get; } = new("keepassxc.forgetPairing", "Forget Pairing");

    private readonly KeePassXcEndpoint _endpoint;
    private readonly Func<CancellationToken, Task<KeePassXcStatus>> _check;
    private readonly KeePassXcPairingStore _pairings;
    private readonly ILogger<KeePassXcClient> _clientLogger;
    private readonly KeePassXcWatcher? _watcher;

    private KeePassXcStatus? _last;
    private DateTimeOffset? _checkedAt;

    /// <param name="endpoint">Where KeePassXC listens.</param>
    /// <param name="check">Checks KeePassXC there.</param>
    /// <param name="pairings">Where pairing keeps its keys.</param>
    /// <param name="clientLogger">For the dialogs' clients.</param>
    /// <param name="watcher">Hears KeePassXC's messages; this disposes it. Null to only check.</param>
    public KeePassXcActiveVault(KeePassXcEndpoint endpoint, Func<CancellationToken, Task<KeePassXcStatus>> check,
        KeePassXcPairingStore pairings, ILogger<KeePassXcClient>? clientLogger = null, KeePassXcWatcher? watcher = null)
    {
        _endpoint = endpoint;
        _check = check;
        _pairings = pairings;
        _clientLogger = clientLogger ?? NullLogger<KeePassXcClient>.Instance;
        _watcher = watcher;
        if (_watcher is not null) _watcher.Changed += RequestCheck;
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
                    Unlock,
                    [Unlock, ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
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
        // Watching first, so a change just after the check isn't missed.
        if (_watcher is not null) await _watcher.WatchAsync(ct).ConfigureAwait(true);
        var found = await _check(ct).ConfigureAwait(true);
        return checkedAt =>
        {
            var before = _last;
            _last = found;
            _checkedAt = checkedAt;
            return before is null ? null : ChangeNotice(before.State, found.State);
        };
    }

    /// <summary>
    /// The status-bar notice for a change a check found, or null when the state didn't change. As for KeePass,
    /// changes to or from <see cref="KeePassXcConnectionState.NotPaired"/> get none.
    /// </summary>
    internal static string? ChangeNotice(KeePassXcConnectionState before, KeePassXcConnectionState after)
    {
        if (before == after || before == KeePassXcConnectionState.NotPaired || after == KeePassXcConnectionState.NotPaired)
            return null;

        return after switch
        {
            KeePassXcConnectionState.NotRunning => "KeePassXC stopped responding",
            KeePassXcConnectionState.PairingRejected => "KeePassXC rejected PolyTerm's pairing. Pair again to use KeePassXC.",
            KeePassXcConnectionState.Locked => before == KeePassXcConnectionState.NotRunning
                ? "KeePassXC is responding again, but its database is locked"
                : "KeePassXC database locked",
            _ => before switch
            {
                KeePassXcConnectionState.NotRunning => "KeePassXC is responding again",
                KeePassXcConnectionState.Locked => "KeePassXC database unlocked",
                _ => "KeePassXC connected",
            },
        };
    }

    public override async Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice)
    {
        if (action == Pair)
            return await new KeePassXcPairingDialog(_endpoint, _pairings, _clientLogger).ShowDialog<bool>(owner).ConfigureAwait(true);
        if (action == Unlock)
            return await new KeePassXcUnlockDialog(_endpoint, _clientLogger).ShowDialog<bool>(owner).ConfigureAwait(true);
        if (action != ForgetPairing) return false;

        await _pairings.RemoveAllAsync().ConfigureAwait(true);
        notice("KeePassXC pairing forgotten. Pair again to use KeePassXC.");
        return true;
    }

    /// <summary>
    /// Pairing is offered where that's the problem, and a locked database has KeePassXC ask for it to be unlocked,
    /// with the connect carrying on once it is (issue #656). A KeePassXC that isn't running is the user's to start, so
    /// that offers Retry. KeePassXC is checked again first, so one fixed meanwhile answers true without asking.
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
            KeePassXcConnectionState.Locked => await run(Unlock).ConfigureAwait(true),
            _ => await askRetry(
                "KeePassXC isn't answering. Start it, turn on browser integration and unlock your database. Then choose Retry.")
                .ConfigureAwait(true),
        };
    }

    public override void Dispose()
    {
        if (_watcher is not null)
        {
            _watcher.Changed -= RequestCheck;
            _ = _watcher.DisposeAsync().AsTask(); // Waits for a connect under way, which mustn't hold up closing.
        }

        base.Dispose();
    }
}
