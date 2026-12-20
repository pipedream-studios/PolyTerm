using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Vault;

/// <summary>
/// Bitwarden while it's this run's vault. Its state is in memory, so it's read whenever the client says it changed,
/// and only checked with the server for Refresh Status (issue #500).
/// </summary>
internal sealed class BitwardenActiveVault : ActiveVault
{
    public static VaultAction Unlock { get; } = new("bitwarden.unlock", "Unlock…");
    public static VaultAction LogIn { get; } = new("bitwarden.logIn", "Log In…");
    public static VaultAction Lock { get; } = new("bitwarden.lock", "Lock");

    private readonly BitwardenApiClient _client;
    private readonly Func<string> _lastEmail;
    private readonly ILogger? _logger;
    private string? _serverError;

    /// <param name="client">This run's client.</param>
    /// <param name="lastEmail">Reads the account of the last successful login, empty before the first.</param>
    /// <param name="logger">Logs how auto-unlock went.</param>
    public BitwardenActiveVault(BitwardenApiClient client, Func<string> lastEmail, ILogger? logger = null)
    {
        _client = client;
        _lastEmail = lastEmail;
        _logger = logger;
        _client.StatusChanged += OnStatusChanged;
    }

    public override VaultDefinition Definition => BitwardenVault.Instance;

    public override VaultStatus Describe(DateTimeOffset now) =>
        Describe(_client.CheckStatus(), _client.AccountEmail, _client.BaseUrl, now, Volatile.Read(ref _serverError));

    /// <summary>What the status bar item shows for <paramref name="state"/>.</summary>
    /// <param name="state">The client's state.</param>
    /// <param name="account">The account logged in this run, locked or not.</param>
    /// <param name="server">The vault server.</param>
    /// <param name="checkedAt">When the state was read.</param>
    /// <param name="serverError">Non-null when the last check couldn't reach the server while unlocked (issue #653).</param>
    internal static VaultStatus Describe(
        BitwardenAuthStatus state, string? account, string? server, DateTimeOffset? checkedAt, string? serverError = null)
    {
        var lines = new List<string> { $"Bitwarden vault at {server ?? "an unknown server"}" };
        VaultStatus status;
        switch (state)
        {
            case BitwardenAuthStatus.Unlocked when serverError is { Length: > 0 }:
                lines.Add($"Unlocked, as {account}, but the server couldn't be reached.");
                lines.Add(serverError);
                status = new VaultStatus("Bitwarden: Unreachable", VaultSeverity.Danger, VaultStatusDescriber.ProblemIcon, "",
                    VaultAction.OpenVaultProvider,
                    [Lock, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case BitwardenAuthStatus.Unlocked:
                lines.Add($"Unlocked, as {account}.");
                status = new VaultStatus("Bitwarden: Unlocked", VaultSeverity.Success, VaultStatusDescriber.UnlockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [Lock, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case BitwardenAuthStatus.Locked:
                lines.Add($"Locked. Logged in earlier as {account}: unlock with the master password.");
                status = new VaultStatus("Bitwarden: Locked", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    Unlock,
                    [Unlock, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            default:
                lines.Add("Not logged in. Connections can't use Bitwarden credentials until you log in.");
                status = new VaultStatus("Bitwarden: Logged out", VaultSeverity.Warning, VaultStatusDescriber.LockedIcon, "",
                    LogIn,
                    [LogIn, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
        }

        return status with { Tooltip = VaultStatusDescriber.Tooltip(lines, checkedAt) };
    }

    /// <summary>
    /// The login persisted by "Remember this device", if there's an account to look one up for. Never throws
    /// (issue #488).
    /// </summary>
    public override Task<string?> StartUpAsync() => _lastEmail() is { Length: > 0 } email
        ? ReportAutoUnlockAsync(_client.TryAutoUnlockAsync(email))
        : Task.FromResult<string?>(null);

    /// <summary>The notice for how <paramref name="attempt"/> went. Never throws.</summary>
    internal async Task<string?> ReportAutoUnlockAsync(Task<BitwardenAutoUnlockResult> attempt)
    {
        try
        {
            var result = await attempt.ConfigureAwait(false);
            _logger?.LogInformation("Bitwarden auto-unlock at start-up: {Result}.", result);
            return AutoUnlockNotice(result);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Bitwarden auto-unlock at start-up failed.");
            return $"Bitwarden couldn't unlock automatically: {ex.Message}";
        }
    }

    /// <summary>
    /// The status-bar notice for how the start-up auto-unlock went, or null when there's nothing to say: no saved
    /// login to try, or the user unlocked it first.
    /// </summary>
    internal static string? AutoUnlockNotice(BitwardenAutoUnlockResult result) => result switch
    {
        BitwardenAutoUnlockResult.Unlocked => "Bitwarden unlocked automatically",
        BitwardenAutoUnlockResult.ServerUnavailable => "Bitwarden couldn't unlock automatically: the vault server isn't available",
        BitwardenAutoUnlockResult.Refused => "Bitwarden couldn't unlock automatically: the saved login has expired. Log in again.",
        BitwardenAutoUnlockResult.Unreadable => "Bitwarden couldn't unlock automatically: the saved login is unreadable. Log in again.",
        _ => null,
    };

    public override async Task VerifyAsync(CancellationToken ct)
    {
        if (_client.CheckStatus() != BitwardenAuthStatus.Unlocked)
        {
            Volatile.Write(ref _serverError, null);
            return;
        }

        var check = await _client.VerifySessionAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _serverError, check.Status == BitwardenAuthStatus.Unlocked ? check.Error : null);
    }

    public override VaultAction LogInAction => LogIn;

    public override async Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice)
    {
        if (action == Unlock || action == LogIn)
        {
            var succeeded = await new BitwardenLoginDialog(_client, _client.CheckStatus()).ShowDialog<bool>(owner).ConfigureAwait(true);
            if (succeeded)
            {
                Volatile.Write(ref _serverError, null);
                RaiseChanged();
            }
            return succeeded;
        }
        if (action != Lock) return false;

        _client.Lock();
        return true;
    }

    /// <summary>
    /// Offers Unlock or Log In when the vault isn't unlocked, or Retry when the server couldn't be reached (issue #653).
    /// When the problem is an unreachable server, verifies with the server first so one that came back meanwhile
    /// retries without asking.
    /// </summary>
    public override async Task<bool> FixAsync(
        VaultUnavailableException problem, Func<VaultAction, Task<bool>> run, Func<string, Task<bool>> askRetry)
    {
        var status = _client.CheckStatus();
        if (status != BitwardenAuthStatus.Unlocked)
        {
            await run(status == BitwardenAuthStatus.Locked ? Unlock : LogIn).ConfigureAwait(true);
            return _client.CheckStatus() == BitwardenAuthStatus.Unlocked;
        }

        if (problem.Problem != VaultProblem.NotRunning) return true;

        var check = await _client.VerifySessionAsync(CancellationToken.None).ConfigureAwait(true);
        if (check.Error is not null)
        {
            Volatile.Write(ref _serverError, check.Error);
            RaiseChanged();
            return await askRetry(RetryPrompt(_client.BaseUrl)).ConfigureAwait(true);
        }

        Volatile.Write(ref _serverError, null);
        RaiseChanged();
        if (check.Status == BitwardenAuthStatus.Unlocked) return true;

        await run(check.Status == BitwardenAuthStatus.Locked ? Unlock : LogIn).ConfigureAwait(true);
        return _client.CheckStatus() == BitwardenAuthStatus.Unlocked;
    }

    /// <summary>What a connect asks when the Bitwarden server couldn't be reached or answered with an error (issue #653).</summary>
    internal static string RetryPrompt(string? server) =>
        $"The Bitwarden server at {server ?? "an unknown server"} isn't answering. Check your network connection and that the server is running, then choose Retry.";

    public override void Dispose()
    {
        _client.StatusChanged -= OnStatusChanged;
        base.Dispose();
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        Volatile.Write(ref _serverError, null);
        RaiseChanged();
    }
}
