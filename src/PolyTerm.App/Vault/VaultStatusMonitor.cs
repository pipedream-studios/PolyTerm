using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Vault;

/// <summary>
/// Keeps the status bar's vault item up to date (issue #487). Bitwarden's state is in memory, so it's read whenever
/// it changes. KeePass needs a KeePassRPC connection, so it's checked at start-up, after any vault action, after a
/// connection fails, and when the window gains focus, at most once every <see cref="FocusCheckInterval"/>. There's
/// no background timer (decided 2026-12-03).
///
/// Call everything on the UI thread; <see cref="Status"/> changes there too.
/// </summary>
public sealed partial class VaultStatusMonitor : ObservableObject, IDisposable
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
    private readonly CancellationTokenSource _disposed = new();

    private KeePassStatus? _keePass;
    private DateTimeOffset? _checkedAt;
    private DateTimeOffset? _lastKeePassCheckStarted;
    private Task? _keePassCheck;

    /// <param name="activeProvider">The provider this run uses: "None", "KeePass" or "Bitwarden".</param>
    /// <param name="savedProvider">Reads the provider in settings now, to tell when a restart is pending.</param>
    /// <param name="bitwarden">Bitwarden's client, when it's the active provider.</param>
    /// <param name="checkKeePass">Checks KeePass, when it's the active provider.</param>
    /// <param name="keePassPort">The KeePassRPC port this run uses.</param>
    /// <param name="now">The clock.</param>
    /// <param name="post">Runs an action on the UI thread; Bitwarden can change on a pool thread.</param>
    public VaultStatusMonitor(
        string activeProvider,
        Func<string> savedProvider,
        BitwardenApiClient? bitwarden,
        Func<CancellationToken, Task<KeePassStatus>>? checkKeePass,
        int keePassPort,
        Func<DateTimeOffset> now,
        Action<Action> post)
    {
        _activeProvider = activeProvider;
        _savedProvider = savedProvider;
        _bitwarden = activeProvider == VaultStatusDescriber.BitwardenName ? bitwarden : null;
        _checkKeePass = activeProvider == VaultStatusDescriber.KeePassName ? checkKeePass : null;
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

    /// <summary>The Bitwarden client, when Bitwarden is the active provider; the vault item's actions use it.</summary>
    public BitwardenApiClient? Bitwarden => _bitwarden;

    /// <summary>The KeePassRPC port this run uses.</summary>
    public int KeePassPort => _keePassPort;

    /// <summary>Checks KeePass for the first time. Call once the window is up.</summary>
    public Task StartAsync() => CheckKeePassAsync();

    /// <summary>Reads everything again, checking KeePass now: for Refresh Status and after a vault action.</summary>
    public Task RefreshAsync()
    {
        Update();
        return CheckKeePassAsync();
    }

    /// <summary>The window gained focus: checks KeePass, unless a check started less than <see cref="FocusCheckInterval"/> ago.</summary>
    public Task OnWindowActivatedAsync()
    {
        Update(); // A restart can have become pending, or stopped being, in a dialog.
        if (_lastKeePassCheckStarted is { } last && _now() - last < FocusCheckInterval) return Task.CompletedTask;
        return CheckKeePassAsync();
    }

    /// <summary>A connection failed. It may have needed KeePass, so KeePass is checked now.</summary>
    public Task OnConnectionFailedAsync() => CheckKeePassAsync();

    /// <summary>
    /// Checks KeePass, unless KeePass isn't the active provider. A check already running is awaited instead of
    /// starting another. Never throws: a failed check reads as "not running".
    /// </summary>
    private Task CheckKeePassAsync()
    {
        if (_checkKeePass is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_keePassCheck is { IsCompleted: false } running) return running;

        _lastKeePassCheckStarted = _now();
        return _keePassCheck = RunKeePassCheckAsync(_checkKeePass);
    }

    private async Task RunKeePassCheckAsync(Func<CancellationToken, Task<KeePassStatus>> check)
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
            _keePass = result;
            _checkedAt = _now();
            Update();
        });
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
        Status = VaultStatusDescriber.Describe(new VaultStatusInput(
            _activeProvider,
            _savedProvider(),
            _bitwarden?.CheckStatus(),
            _bitwarden?.AccountEmail,
            _bitwarden?.BaseUrl,
            _keePass,
            _keePassPort,
            _checkedAt));
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested) return;
        _disposed.Cancel();
        if (_bitwarden is not null) _bitwarden.StatusChanged -= OnBitwardenStatusChanged;
        _disposed.Dispose();
    }
}
