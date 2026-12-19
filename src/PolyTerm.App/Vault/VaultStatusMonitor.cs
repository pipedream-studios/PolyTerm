using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Vault;

/// <summary>
/// Keeps the status bar's vault item up to date (issue #487). Bitwarden's state is in memory, so it's read whenever
/// it changes. KeePass needs a KeePassRPC connection, so it's checked at start-up, after any vault action, after a
/// connection fails, and when the window gains focus, at most once every <see cref="FocusCheckInterval"/>. There's
/// no background timer (decided 2026-12-03).
///
/// It also says in the status bar when the vault changes without the user doing it (issue #488): how Bitwarden's
/// start-up auto-unlock went, and each KeePass change that a focus or failed-connection check finds. The first check,
/// and checks after the user's own actions (<see cref="RefreshAsync"/>), only set what later checks compare with.
///
/// Call everything on the UI thread; <see cref="Status"/> changes there too.
/// </summary>
public sealed partial class VaultStatusMonitor : ObservableObject, IVaultStatusSource, IDisposable
{
    /// <summary>The least time between two KeePass checks started by the window gaining focus.</summary>
    public static readonly TimeSpan FocusCheckInterval = TimeSpan.FromSeconds(30);

    private readonly string _activeProvider;
    private readonly Func<string> _savedProvider;
    private readonly BitwardenApiClient? _bitwarden;
    private readonly Func<CancellationToken, Task<KeePassStatus>>? _checkKeePass;
    private readonly int _keePassPort;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<Action> _post;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _disposed = new();

    private Action<string>? _showNotice;
    private readonly List<string> _pendingNotices = [];

    private KeePassStatus? _keePass;
    private DateTimeOffset? _checkedAt;
    private DateTimeOffset? _lastKeePassCheckStarted;
    private Task? _keePassCheck;
    private Task? _bitwardenCheck;

    /// <param name="activeProvider">The ID of the vault this run uses, or <see cref="VaultRegistry.NoneId"/>.</param>
    /// <param name="savedProvider">Reads the provider in settings now, to tell when a restart is pending.</param>
    /// <param name="bitwarden">Bitwarden's client, when it's the active provider.</param>
    /// <param name="checkKeePass">Checks KeePass, when it's the active provider.</param>
    /// <param name="keePassPort">The KeePassRPC port this run uses.</param>
    /// <param name="now">The clock.</param>
    /// <param name="post">Runs an action on the UI thread; Bitwarden can change on a pool thread.</param>
    /// <param name="logger">Logs each notice and how auto-unlock went.</param>
    public VaultStatusMonitor(
        string activeProvider,
        Func<string> savedProvider,
        BitwardenApiClient? bitwarden,
        Func<CancellationToken, Task<KeePassStatus>>? checkKeePass,
        int keePassPort,
        Func<DateTimeOffset> now,
        Action<Action> post,
        ILogger? logger = null)
    {
        _logger = logger;
        _activeProvider = activeProvider;
        _savedProvider = savedProvider;
        var activeId = VaultRegistry.Find(activeProvider)?.Id;
        _bitwarden = activeId == BitwardenVault.VaultId ? bitwarden : null;
        _checkKeePass = activeId == KeePassVault.VaultId ? checkKeePass : null;
        _keePassPort = keePassPort;
        _now = now;
        _post = post;

        if (_bitwarden is not null) _bitwarden.StatusChanged += OnBitwardenStatusChanged;
        Update();
    }

    /// <summary>What the vault item shows; null hides it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasStatus))]
    private VaultStatus? _status;

    public bool HasStatus => Status is not null;

    /// <summary>
    /// The state of the vault this run uses, ignoring a provider change that waits for a restart: what the credential
    /// picker shows (issue #491). Null when this run uses no external vault.
    /// </summary>
    [ObservableProperty]
    private VaultStatus? _providerStatus;

    /// <summary>The <c>ProviderId</c> of the vault this run uses ("bitwarden" or "keepass"), or null for none.</summary>
    public string? ProviderId => VaultStatusDescriber.ProviderIdFor(_activeProvider);

    /// <summary>The Bitwarden client, when Bitwarden is the active provider; the vault item's actions use it.</summary>
    public BitwardenApiClient? Bitwarden => _bitwarden;

    /// <summary>The KeePassRPC port this run uses.</summary>
    public int KeePassPort => _keePassPort;

    /// <summary>
    /// Shows the monitor's notices through <paramref name="show"/> (the status bar's), starting with any raised
    /// before it was attached: auto-unlock can finish before the window exists. UI thread only.
    /// </summary>
    public void AttachNotices(Action<string> show)
    {
        _showNotice = show;
        foreach (var notice in _pendingNotices) show(notice);
        _pendingNotices.Clear();
    }

    /// <summary>
    /// Says how Bitwarden's start-up auto-unlock went, once <paramref name="attempt"/> finishes (issue #488): a
    /// notice when it unlocked or failed, none when there was nothing to try. Never throws.
    /// </summary>
    public async Task ReportAutoUnlockAsync(Task<BitwardenAutoUnlockResult> attempt)
    {
        string? notice;
        try
        {
            var result = await attempt.ConfigureAwait(false);
            _logger?.LogInformation("Bitwarden auto-unlock at start-up: {Result}.", result);
            notice = VaultStatusDescriber.AutoUnlockNotice(result);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Bitwarden auto-unlock at start-up failed.");
            notice = $"Bitwarden couldn't unlock automatically: {ex.Message}";
        }

        if (notice is null) return;
        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            ShowNotice(notice);
        });
    }

    /// <summary>Checks KeePass for the first time. Call once the window is up. What it finds gets no notice.</summary>
    public Task StartAsync() => CheckKeePassAsync(announce: false);

    /// <summary>
    /// Reads everything again, checking KeePass now and (when <paramref name="verifyBitwarden"/> is true,
    /// issue #500) verifying an unlocked Bitwarden session against the server: for Refresh Status and after
    /// a vault action. The user did this, so what it finds gets no notice. A check already running is let
    /// finish first, so the result is read after the action.
    /// </summary>
    public async Task RefreshAsync(bool verifyBitwarden = true)
    {
        Update();
        if (verifyBitwarden && _bitwarden is not null && _bitwarden.CheckStatus() == BitwardenAuthStatus.Unlocked)
        {
            if (_bitwardenCheck is { IsCompleted: false } runningBw) await runningBw.ConfigureAwait(true);
            await VerifyBitwardenAsync().ConfigureAwait(true);
        }
        if (_keePassCheck is { IsCompleted: false } running) await running.ConfigureAwait(true);
        await CheckKeePassAsync(announce: false).ConfigureAwait(true);
    }

    private Task VerifyBitwardenAsync()
    {
        if (_bitwarden is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_bitwardenCheck is { IsCompleted: false } running) return running;

        return _bitwardenCheck = RunBitwardenVerifyAsync(_bitwarden);
    }

    private async Task RunBitwardenVerifyAsync(BitwardenApiClient bitwarden)
    {
        try
        {
            await bitwarden.VerifySessionAsync(_disposed.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Bitwarden session verification failed.");
        }

        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            Update();
        });
    }

    /// <summary>The window gained focus: checks KeePass, unless a check started less than <see cref="FocusCheckInterval"/> ago.</summary>
    public Task OnWindowActivatedAsync()
    {
        Update(); // A restart can have become pending, or stopped being, in a dialog.
        if (_lastKeePassCheckStarted is { } last && _now() - last < FocusCheckInterval) return Task.CompletedTask;
        return CheckKeePassAsync(announce: true);
    }

    /// <summary>A connection failed. It may have needed KeePass, so KeePass is checked now.</summary>
    public Task OnConnectionFailedAsync() => CheckKeePassAsync(announce: true);

    /// <summary>
    /// Checks KeePass, unless KeePass isn't the active provider. A check already running is awaited instead of
    /// starting another. Never throws: a failed check reads as "not running".
    /// </summary>
    /// <param name="announce">Show a notice if the state differs from the last check's (issue #488).</param>
    private Task CheckKeePassAsync(bool announce)
    {
        if (_checkKeePass is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_keePassCheck is { IsCompleted: false } running) return running;

        _lastKeePassCheckStarted = _now();
        return _keePassCheck = RunKeePassCheckAsync(_checkKeePass, announce);
    }

    private async Task RunKeePassCheckAsync(Func<CancellationToken, Task<KeePassStatus>> check, bool announce)
    {
        KeePassStatus result;
        try
        {
            result = await check(_disposed.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new KeePassStatus(KeePassConnectionState.NotRunning, _keePassPort, Error: ex.Message);
        }

        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            var before = _keePass;
            _keePass = result;
            _checkedAt = _now();
            Update();
            if (announce && before is not null
                && VaultStatusDescriber.KeePassChangeNotice(before.State, result.State) is { } notice)
                ShowNotice(notice);
        });
    }

    /// <summary>Shows <paramref name="notice"/> in the status bar, or keeps it until <see cref="AttachNotices"/>. UI thread only.</summary>
    private void ShowNotice(string notice)
    {
        _logger?.LogInformation("Vault notice: {Notice}", notice);
        if (_showNotice is { } show) show(notice);
        else _pendingNotices.Add(notice);
    }

    private void OnBitwardenStatusChanged(object? sender, EventArgs e) => _post(() =>
    {
        if (_disposed.IsCancellationRequested) return;
        Update();
    });

    /// <summary>Describes the vault again from what's known now.</summary>
    public void Update()
    {
        if (_bitwarden is not null) _checkedAt = _now(); // read from memory, so always current
        var input = new VaultStatusInput(
            _activeProvider,
            _savedProvider(),
            _bitwarden?.CheckStatus(),
            _bitwarden?.AccountEmail,
            _bitwarden?.BaseUrl,
            _keePass,
            _keePassPort,
            _checkedAt);
        Status = VaultStatusDescriber.Describe(input);
        ProviderStatus = VaultStatusDescriber.Describe(input with { SavedProvider = _activeProvider });
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested) return;
        _disposed.Cancel();
        if (_bitwarden is not null) _bitwarden.StatusChanged -= OnBitwardenStatusChanged;
        _disposed.Dispose();
    }
}
