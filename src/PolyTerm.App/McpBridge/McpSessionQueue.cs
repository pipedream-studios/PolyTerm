namespace PolyTerm.App.McpBridge;

/// <summary>
/// Runs the bridge's calls on one session one at a time, in the order they arrived, across all pipe clients
/// (issue #414). Two commands running together on one terminal would mix their input and output. Calls on
/// different sessions don't wait for each other.
/// </summary>
/// <remarks>
/// Not a <see cref="SemaphoreSlim"/> per session: that doesn't promise first-in, first-out. Here a call's place
/// is taken by <see cref="Enter"/>, which is synchronous, so the order is the order the calls were read in.
/// </remarks>
internal sealed class McpSessionQueue
{
    private readonly object _lock = new();

    /// <summary>For each session with calls in the queue, the task that completes once the last of them has left it.</summary>
    private readonly Dictionary<Guid, Task> _tails = [];

    /// <summary>How many sessions have a call queued or running.</summary>
    internal int ActiveSessions
    {
        get { lock (_lock) { return _tails.Count; } }
    }

    /// <summary>
    /// Takes the next place in <paramref name="sessionId"/>'s queue. The caller must wait for its turn, and
    /// dispose the result whether or not it got one.
    /// </summary>
    public Ticket Enter(Guid sessionId)
    {
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            var ahead = _tails.GetValueOrDefault(sessionId, Task.CompletedTask);
            _tails[sessionId] = left.Task;
            return new Ticket(this, sessionId, ahead, left);
        }
    }

    private void Remove(Guid sessionId, Task tail)
    {
        lock (_lock)
        {
            if (_tails.TryGetValue(sessionId, out var current) && current == tail)
                _tails.Remove(sessionId);
        }
    }

    /// <summary>One call's place in a session's queue.</summary>
    internal sealed class Ticket(McpSessionQueue queue, Guid sessionId, Task ahead, TaskCompletionSource left) : IDisposable
    {
        private int _disposed;

        /// <summary>
        /// Whether another call was ahead when this one joined the queue. Decided then, so that it's still true
        /// if the one ahead has finished by the time this call gets to wait.
        /// </summary>
        public bool HadToWait { get; } = !ahead.IsCompleted;

        /// <summary>Completes when every call ahead of this one has left the queue.</summary>
        public Task WaitAsync(CancellationToken ct) => ahead.WaitAsync(ct);

        /// <summary>
        /// Leaves the queue. A call that gave up waiting doesn't let the one behind it start early: that one
        /// still waits for everything that was ahead of this one.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (ahead.IsCompleted)
                Leave();
            else
                ahead.ContinueWith(_ => Leave(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Leave()
        {
            left.TrySetResult();
            queue.Remove(sessionId, left.Task);
        }
    }
}
