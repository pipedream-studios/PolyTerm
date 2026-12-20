using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace PolyTerm.App.Vault;

/// <summary>
/// Keeps the status bar's vault item up to date (issue #487), for whichever vault this run uses. It reads the vault
/// whenever it says it changed. A vault that has to be asked (<see cref="ActiveVault.CheckAsync"/>) is checked at
/// start-up, after any vault action, after a connection fails, when the window gains focus, at most once every
/// <see cref="FocusCheckInterval"/>, and when the vault asks (issue #656). There's no background timer (decided
/// 2026-12-03).
///
/// It also says in the status bar when the vault changes without the user doing it (issue #488): how its start-up
/// went, and each change that a focus or failed-connection check finds. The first check, and checks after the user's
/// own actions (<see cref="RefreshAsync"/>), only set what later checks compare with.
///
/// Call everything on the UI thread; <see cref="Status"/> changes there too.
/// </summary>
public sealed partial class VaultStatusMonitor : ObservableObject, IVaultStatusSource, IDisposable
{
    /// <summary>The least time between two checks started by the window gaining focus.</summary>
    public static readonly TimeSpan FocusCheckInterval = TimeSpan.FromSeconds(30);

    private readonly ActiveVault? _vault;
    private readonly Func<string> _savedProvider;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<Action> _post;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _disposed = new();

    private Action<string>? _showNotice;
    private readonly List<string> _pendingNotices = [];

    private DateTimeOffset? _lastCheckStarted;
    private Task? _check;
    private Task? _verification;

    /// <param name="vault">The vault this run uses, or null for none. The monitor disposes it.</param>
    /// <param name="savedProvider">Reads the provider in settings now, to tell when a restart is pending.</param>
    /// <param name="now">The clock.</param>
    /// <param name="post">Runs an action on the UI thread; a vault can change on a pool thread.</param>
    /// <param name="logger">Logs each notice.</param>
    internal VaultStatusMonitor(
        ActiveVault? vault,
        Func<string> savedProvider,
        Func<DateTimeOffset> now,
        Action<Action> post,
        ILogger? logger = null)
    {
        _vault = vault;
        _savedProvider = savedProvider;
        _now = now;
        _post = post;
        _logger = logger;

        if (_vault is not null)
        {
            _vault.Changed += OnVaultChanged;
            _vault.CheckRequested += OnCheckRequested;
        }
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

    /// <summary>The <c>ProviderId</c> of the vault this run uses, or null for none.</summary>
    public string? ProviderId => _vault?.Definition.Id;

    /// <summary>The vault this run uses, for its actions; null for none.</summary>
    internal ActiveVault? Active => _vault;

    /// <summary>
    /// Shows the monitor's notices through <paramref name="show"/> (the status bar's), starting with any raised
    /// before it was attached: the vault's start-up can finish before the window exists. UI thread only.
    /// </summary>
    public void AttachNotices(Action<string> show)
    {
        _showNotice = show;
        foreach (var notice in _pendingNotices) show(notice);
        _pendingNotices.Clear();
    }

    /// <summary>
    /// Runs the vault's start-up, such as Bitwarden's auto-unlock, and says how it went (issue #488). Call once, as
    /// PolyTerm starts. Never throws.
    /// </summary>
    public async Task ReportStartUpAsync()
    {
        if (_vault is null) return;

        string? notice;
        try
        {
            notice = await _vault.StartUpAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "{Vault}'s start-up failed.", _vault.Definition.DisplayName);
            notice = $"{_vault.Definition.DisplayName}: {ex.Message}";
        }

        if (notice is null) return;
        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            ShowNotice(notice);
        });
    }

    /// <summary>Checks the vault for the first time. Call once the window is up. What it finds gets no notice.</summary>
    public Task StartAsync() => CheckAsync(announce: false);

    /// <summary>
    /// Reads everything again, checking the vault now and (when <paramref name="verify"/> is true, issue #500)
    /// asking it whether what's known still holds: for Refresh Status and after a vault action. The user did this, so
    /// what it finds gets no notice. A check already running is let finish first, so the result is read after the
    /// action.
    /// </summary>
    public async Task RefreshAsync(bool verify = true)
    {
        Update();
        if (verify)
        {
            if (_verification is { IsCompleted: false } verifying) await verifying.ConfigureAwait(true);
            await VerifyAsync().ConfigureAwait(true);
        }
        if (_check is { IsCompleted: false } running) await running.ConfigureAwait(true);
        await CheckAsync(announce: false).ConfigureAwait(true);
    }

    private Task VerifyAsync()
    {
        if (_vault is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_verification is { IsCompleted: false } running) return running;

        return _verification = RunVerifyAsync(_vault);
    }

    private async Task RunVerifyAsync(ActiveVault vault)
    {
        try
        {
            await vault.VerifyAsync(_disposed.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "{Vault} verification failed.", vault.Definition.DisplayName);
        }

        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            Update();
        });
    }

    /// <summary>The window gained focus: checks the vault, unless a check started less than <see cref="FocusCheckInterval"/> ago.</summary>
    public Task OnWindowActivatedAsync()
    {
        Update(); // A restart can have become pending, or stopped being, in a dialog.
        if (_lastCheckStarted is { } last && _now() - last < FocusCheckInterval) return Task.CompletedTask;
        return CheckAsync(announce: true);
    }

    /// <summary>A connection failed. It may have needed the vault, so the vault is checked now.</summary>
    public Task OnConnectionFailedAsync() => CheckAsync(announce: true);

    /// <summary>
    /// Checks the vault, if it's one that has to be asked. A check already running is awaited instead of starting
    /// another. Never throws.
    /// </summary>
    /// <param name="announce">Show a notice if the state differs from the last check's (issue #488).</param>
    private Task CheckAsync(bool announce)
    {
        if (_vault is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_check is { IsCompleted: false } running) return running;

        _lastCheckStarted = _now();
        return _check = RunCheckAsync(_vault, announce);
    }

    private async Task RunCheckAsync(ActiveVault vault, bool announce)
    {
        VaultCheckResult found;
        try
        {
            if (vault.CheckAsync(_disposed.Token) is not { } check) return;
            found = await check.ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "{Vault} check failed.", vault.Definition.DisplayName);
            return;
        }

        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            var notice = found(_now());
            Update();
            if (announce && notice is not null) ShowNotice(notice);
        });
    }

    /// <summary>Shows <paramref name="notice"/> in the status bar, or keeps it until <see cref="AttachNotices"/>. UI thread only.</summary>
    private void ShowNotice(string notice)
    {
        _logger?.LogInformation("Vault notice: {Notice}", notice);
        if (_showNotice is { } show) show(notice);
        else _pendingNotices.Add(notice);
    }

    private void OnVaultChanged(object? sender, EventArgs e) => _post(() =>
    {
        if (_disposed.IsCancellationRequested) return;
        Update();
    });

    private void OnCheckRequested(object? sender, EventArgs e) => _post(() => _ = RecheckAsync());

    /// <summary>
    /// The vault asked to be checked (issue #656). A check already running may have read it before the change, so
    /// another follows it.
    /// </summary>
    private async Task RecheckAsync()
    {
        if (_check is { IsCompleted: false } running) await running.ConfigureAwait(true);
        await CheckAsync(announce: true).ConfigureAwait(true);
    }

    /// <summary>Describes the vault again from what's known now.</summary>
    public void Update()
    {
        var own = _vault?.Describe(_now());
        var saved = VaultRegistry.Find(_savedProvider());
        Status = saved?.Id == ProviderId
            ? own
            : VaultStatusDescriber.PendingRestart(_vault?.Definition.DisplayName, saved?.DisplayName);
        ProviderStatus = own;
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested) return;
        _disposed.Cancel();
        if (_vault is not null)
        {
            _vault.Changed -= OnVaultChanged;
            _vault.CheckRequested -= OnCheckRequested;
            _vault.Dispose();
        }
        _disposed.Dispose();
    }
}
