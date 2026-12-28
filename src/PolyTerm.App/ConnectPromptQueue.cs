using System.Diagnostics.CodeAnalysis;

namespace PolyTerm.App;

/// <summary>
/// Serialises modal prompts raised while connecting — login, vault unlock/fix, pre-connect warnings and
/// host-key/certificate change dialogs — so concurrent connects (such as opening every connection in a folder,
/// issue #726) show one dialog at a time instead of stacking them on the main window.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "A SemaphoreSlim only holds something to dispose once AvailableWaitHandle is read, which nothing here does.")]
public sealed class ConnectPromptQueue
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly AsyncLocal<Action<bool>?> _watcher = new();

    /// <summary>
    /// Calls <paramref name="asking"/> with true when a connect started later in the calling async method asks
    /// something, and with false once that's answered (issue #826). It hears nothing of other connects' prompts.
    /// </summary>
    public void Watch(Action<bool> asking) => _watcher.Value = asking;

    /// <summary>Runs <paramref name="ask"/> once no other connect-time prompt is open.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> ask, CancellationToken ct = default)
    {
        var watcher = _watcher.Value;
        watcher?.Invoke(true); // before its turn: whatever is open in the meantime is for the same person to answer
        try
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ask().ConfigureAwait(false);
            }
            finally
            {
                _turn.Release();
            }
        }
        finally
        {
            watcher?.Invoke(false);
        }
    }
}
