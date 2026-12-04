using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace PolyTerm.App.Vault;

/// <summary>
/// Keeps the status bar's keyring item up to date (issue #489): the OS keychain, shown only when it has a problem.
/// Only Linux has problems worth showing (checked 2026-12-04: macOS asks to unlock a locked login keychain itself,
/// and Windows' Credential Manager has no lock), so elsewhere there's no keyring service and the item never shows.
///
/// The check is a few D-Bus calls and raises no prompt, so it runs at start-up, whenever the window gains focus
/// (closing a dialog that failed to save a password gives it focus back), after a connection fails, and after an
/// action from the item. A check already running is joined, not repeated.
///
/// Call everything on the UI thread; <see cref="Status"/> changes there too.
/// </summary>
public sealed partial class KeyringStatusMonitor : ObservableObject, IVaultStatusSource, IDisposable
{
    private readonly IKeyringService? _keyring;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<Action> _post;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _disposed = new();

    private KeyringState? _state;
    private Task? _check;

    /// <param name="keyring">The keyring to check; null where the OS keychain has nothing to show (macOS, Windows).</param>
    /// <param name="now">The clock.</param>
    /// <param name="post">Runs an action on the UI thread.</param>
    /// <param name="logger">Logs each change of state.</param>
    public KeyringStatusMonitor(IKeyringService? keyring, Func<DateTimeOffset> now, Action<Action> post, ILogger? logger = null)
    {
        _keyring = keyring;
        _now = now;
        _post = post;
        _logger = logger;
    }

    /// <summary>What the keyring item shows; null hides it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasStatus))]
    private VaultStatus? _status;

    public bool HasStatus => Status is not null;

    /// <summary>The keyring, for the item's Unlock Keyring… action; null where there's none to check.</summary>
    public IKeyringService? Keyring => _keyring;

    /// <summary>What the last check found; null until one finishes.</summary>
    public KeyringState? State => _state;

    /// <summary>Checks for the first time. Call once the window is up.</summary>
    public Task StartAsync() => CheckAsync();

    /// <summary>The window gained focus: something may have changed while it hadn't.</summary>
    public Task OnWindowActivatedAsync() => CheckAsync();

    /// <summary>A connection failed. It may have needed a saved password, so the keyring is checked now.</summary>
    public Task OnConnectionFailedAsync() => CheckAsync();

    /// <summary>Checks again now, after any check already running: for Refresh Status and after an action.</summary>
    public async Task RefreshAsync()
    {
        if (_check is { IsCompleted: false } running) await running.ConfigureAwait(true);
        await CheckAsync().ConfigureAwait(true);
    }

    /// <summary>Checks the keyring, joining a check already running. Never throws.</summary>
    private Task CheckAsync()
    {
        if (_keyring is null || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_check is { IsCompleted: false } running) return running;
        return _check = RunCheckAsync(_keyring);
    }

    private async Task RunCheckAsync(IKeyringService keyring)
    {
        KeyringState result;
        try
        {
            result = await keyring.CheckAsync(_disposed.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new KeyringState(KeyringProblem.NoSecretService, Error: ex.Message);
        }

        _post(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            if (_state != result)
                _logger?.LogInformation("Linux keyring: {Problem}{Error}", result.Problem,
                    result.Error is { } error ? $" ({error})" : "");
            _state = result;
            Status = KeyringStatusDescriber.Describe(result, _now());
        });
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested) return;
        _disposed.Cancel();
        _disposed.Dispose();
    }
}
