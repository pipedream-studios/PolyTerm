using Avalonia.Controls;
using PolyTerm.Engine;

namespace PolyTerm.App.Vault;

/// <summary>
/// Takes up what <see cref="ActiveVault.CheckAsync"/> found. Runs on the UI thread.
/// </summary>
/// <param name="checkedAt">The time now.</param>
/// <returns>A status bar notice if the state changed since the last check, or null.</returns>
internal delegate string? VaultCheckResult(DateTimeOffset checkedAt);

/// <summary>
/// The vault this run uses: everything about it that's live (issue #645). Its definition makes one at start-up
/// (<see cref="VaultDefinition.Activate"/>), and the status monitor, the window's vault actions and unlock at connect
/// work through it, so none of them names a vault. Only <see cref="Definition"/> and <see cref="Describe"/> are
/// required; a vault overrides what it can do.
/// </summary>
internal abstract class ActiveVault : IDisposable
{
    public abstract VaultDefinition Definition { get; }

    /// <summary>What the status bar item shows, from what's known now, without asking the vault. UI thread.</summary>
    /// <param name="now">The time now, for a vault whose state is always current.</param>
    public abstract VaultStatus Describe(DateTimeOffset now);

    /// <summary>The state changed by itself. Raised on any thread.</summary>
    public event EventHandler? Changed;

    protected void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Something changed that only <see cref="CheckAsync"/> can show. The monitor checks again, and says what
    /// changed in the status bar (issue #656). Raised on any thread.
    /// </summary>
    public event EventHandler? CheckRequested;

    protected void RequestCheck() => CheckRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Anything it does by itself as PolyTerm starts, such as unlocking. Returns a status bar notice saying how it
    /// went, or null for nothing to say.
    /// </summary>
    public virtual Task<string?> StartUpAsync() => Task.FromResult<string?>(null);

    /// <summary>
    /// Looks at the vault, for one that doesn't raise <see cref="Changed"/> itself: at start-up, after a vault
    /// action, after a failed connection and when the window gains focus. Null for a vault with nothing to look at.
    /// </summary>
    public virtual Task<VaultCheckResult>? CheckAsync(CancellationToken ct) => null;

    /// <summary>Asks the vault whether what's known still holds: for Refresh Status.</summary>
    public virtual Task VerifyAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>What its "Login" menu item runs, or null for a vault with no log-in.</summary>
    public virtual VaultAction? LogInAction => null;

    /// <summary>Runs one of its own actions.</summary>
    /// <param name="action">The action.</param>
    /// <param name="owner">The window its dialog opens over.</param>
    /// <param name="notice">Shows a status bar notice.</param>
    /// <returns>Whether it went ahead: false if its dialog was cancelled, or the action isn't this vault's.</returns>
    public virtual Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice) => Task.FromResult(false);

    /// <summary>
    /// Offers to fix what stopped a connection getting its credential (issue #490). Returns true to try the
    /// connection again, including when the vault turns out to be fine already.
    /// </summary>
    /// <param name="problem">What the provider threw.</param>
    /// <param name="run">Runs one of its actions, as the status bar item does.</param>
    /// <param name="askRetry">Shows a message with Retry and Cancel, for what PolyTerm can't fix itself.</param>
    public virtual Task<bool> FixAsync(
        VaultUnavailableException problem, Func<VaultAction, Task<bool>> run, Func<string, Task<bool>> askRetry) =>
        Task.FromResult(false);

    public virtual void Dispose() { }
}
