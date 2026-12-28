namespace PolyTerm.App.McpBridge;

/// <summary>
/// Runs the bridge's calls on one session one at a time, in the order they arrived, across all pipe clients
/// (issue #414). Two commands running together on one terminal would mix their input and output. Calls on
/// different sessions don't wait for each other. A command running as a task lets calls that don't start another
/// command run beside it (<see cref="Ticket.LetOthersRunBeside"/>, issue #825).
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

    /// <summary>
    /// For each session whose running call lets others run beside it, the task that completes once the last of those
    /// has finished.
    /// </summary>
    private readonly Dictionary<Guid, Task> _beside = [];

    /// <summary>How many sessions have a call queued or running.</summary>
    internal int ActiveSessions
    {
        get { lock (_lock) { return _tails.Count; } }
    }

    /// <summary>
    /// Takes the next place in <paramref name="sessionId"/>'s queue. The caller must wait for its turn, and
    /// dispose the result whether or not it got one. With <paramref name="mayRunBeside"/>, and if the call running
    /// now allows it, the call goes ahead of the queue and only waits for others that did the same.
    /// </summary>
    public Ticket Enter(Guid sessionId, bool mayRunBeside = false)
    {
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (mayRunBeside && _beside.TryGetValue(sessionId, out var besideTail))
            {
                _beside[sessionId] = left.Task;
                return new Ticket(this, sessionId, besideTail, left);
            }

            var ahead = _tails.GetValueOrDefault(sessionId, Task.CompletedTask);
            _tails[sessionId] = left.Task;
            return new Ticket(this, sessionId, ahead, left);
        }
    }

    /// <summary>Stops letting calls run beside the one that's leaving, and returns what to wait for before it can.</summary>
    private Task CloseBeside(Guid sessionId)
    {
        lock (_lock)
        {
            _beside.Remove(sessionId, out var tail);
            return tail ?? Task.CompletedTask;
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
        // Both guarded by the queue's lock.
        private bool _disposed;
        private bool _besideOpen;

        /// <summary>
        /// Whether another call was ahead when this one joined the queue. Decided then, so that it's still true
        /// if the one ahead has finished by the time this call gets to wait.
        /// </summary>
        public bool HadToWait { get; } = !ahead.IsCompleted;

        /// <summary>Completes when every call ahead of this one has left the queue.</summary>
        public Task WaitAsync(CancellationToken ct) => ahead.WaitAsync(ct);

        /// <summary>
        /// For the call whose turn it is: from now until it leaves, calls that enter with <c>mayRunBeside</c> don't
        /// wait for it. The queue behind it still does, and for those calls too, so that keys meant for this command
        /// can't end up in the next one.
        /// </summary>
        public void LetOthersRunBeside()
        {
            lock (queue._lock)
            {
                if (_disposed || _besideOpen) return;
                _besideOpen = true;
                queue._beside[sessionId] = Task.CompletedTask;
            }
        }

        /// <summary>
        /// Leaves the queue. A call that gave up waiting doesn't let the one behind it start early: that one
        /// still waits for everything that was ahead of this one.
        /// </summary>
        public void Dispose()
        {
            Task waitFor;
            lock (queue._lock)
            {
                if (_disposed) return;
                _disposed = true;
                waitFor = _besideOpen ? queue.CloseBeside(sessionId) : ahead;
            }

            if (waitFor.IsCompleted)
                Leave();
            else
                waitFor.ContinueWith(_ => Leave(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Leave()
        {
            left.TrySetResult();
            queue.Remove(sessionId, left.Task);
        }
    }
}
