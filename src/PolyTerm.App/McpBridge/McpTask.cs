using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace PolyTerm.App.McpBridge;

/// <summary>How far an <see cref="McpTask"/> has got. A call that ended in an error is <see cref="Completed"/>, as in the MCP specification.</summary>
internal enum McpTaskStatus { Working, Completed, Cancelled }

/// <summary>
/// A call that may outlive the request that made it (issue #825), so that a client can ask about it later, over
/// another connection if need be. Kept by <see cref="McpTaskStore"/>. Knows nothing of what the call does: the call
/// says when it gets to a point where it can't just be dropped (<see cref="TryCommit"/>), and watches
/// <see cref="CancelRequested"/> after that.
/// </summary>
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "A late cancel may still reach the token source, and with no timer or linked token it holds nothing to release.")]
internal sealed class McpTask
{
    /// <summary>How often a client is asked to check a new task.</summary>
    internal static readonly TimeSpan FirstPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How often a client is asked to check a task older than <see cref="NewFor"/>.</summary>
    internal static readonly TimeSpan LaterPollInterval = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan NewFor = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _runLimit;
    private readonly TimeSpan _retention;
    private readonly DateTimeOffset _createdAt;

    private readonly CancellationTokenSource _dropped = new();

    private DateTimeOffset _updatedAt;
    private McpTaskStatus _status = McpTaskStatus.Working;
    private string? _message;
    private object? _result;
    private string? _error;
    private bool _isDropped;
    private bool _committed;
    private bool _cancelRequested;
    private bool _underWay;
    private bool _published;

    internal McpTask(string id, TimeProvider time, TimeSpan runLimit, TimeSpan retention)
    {
        Id = id;
        _time = time;
        _runLimit = runLimit;
        _retention = retention;
        _createdAt = _updatedAt = time.GetUtcNow();
    }

    public string Id { get; }

    /// <summary>Cancelled when the call should stop where it is, without more ado.</summary>
    public CancellationToken Dropped => _dropped.Token;

    /// <summary>
    /// Called once, when the client has been told of the task and its work is under way: from then on the client
    /// may knowingly make other calls beside it.
    /// </summary>
    public Action? RunningInBackground { get; set; }

    /// <summary>Whether the client asked to stop the task after <see cref="TryCommit"/>. The call decides how.</summary>
    public bool CancelRequested
    {
        get { lock (_lock) { return _cancelRequested; } }
    }

    /// <summary>When the task can be forgotten, or null while it's still working.</summary>
    public DateTimeOffset? ExpiresAt
    {
        get { lock (_lock) { return _status == McpTaskStatus.Working ? null : _updatedAt + _retention; } }
    }

    /// <summary>Says what the task is doing now.</summary>
    public void Report(string message)
    {
        lock (_lock)
        {
            if (_status != McpTaskStatus.Working || _message == message) return;
            _message = message;
            _updatedAt = _time.GetUtcNow();
        }
    }

    /// <summary>
    /// The call is about to do what can't be undone. False if it has been dropped, and then it mustn't. After this,
    /// <see cref="RequestCancel"/> only sets <see cref="CancelRequested"/>.
    /// </summary>
    public bool TryCommit()
    {
        lock (_lock)
        {
            if (_isDropped) return false;
            return _committed = true;
        }
    }

    /// <summary>The call has started its work, so others may run beside it.</summary>
    public void MarkUnderWay() => Advance(ref _underWay);

    /// <summary>The client is about to be given the task's ID.</summary>
    public void Publish() => Advance(ref _published);

    private void Advance(ref bool step)
    {
        lock (_lock)
        {
            if (step) return;
            step = true;
            if (!_underWay || !_published) return;
        }
        RunningInBackground?.Invoke();
    }

    /// <summary>Stops the call as when its request is cancelled, whatever it's doing. For before the task is published.</summary>
    public void Drop()
    {
        lock (_lock) { _isDropped = true; }
        _dropped.Cancel();
    }

    /// <summary>The client asked to stop the task. Does nothing if it has finished.</summary>
    public void RequestCancel()
    {
        lock (_lock)
        {
            if (_status != McpTaskStatus.Working) return;
            if (_committed)
            {
                _cancelRequested = true;
                return;
            }
            _isDropped = true;
        }
        _dropped.Cancel(); // outside the lock, because it runs the call's own continuations
    }

    /// <summary>The request to cancel couldn't be carried out, so the task goes on. The client can ask again.</summary>
    public void CancelRefused(string message)
    {
        lock (_lock) { _cancelRequested = false; }
        Report(message);
    }

    public void Complete(object result) => Finish(McpTaskStatus.Completed, null, result, null);

    /// <summary>The call ended in an error, which the client gets as it would from a direct call.</summary>
    public void Fail(string error) => Finish(McpTaskStatus.Completed, null, null, error);

    public void MarkCancelled(string message) => Finish(McpTaskStatus.Cancelled, message, null, null);

    private void Finish(McpTaskStatus status, string? message, object? result, string? error)
    {
        lock (_lock)
        {
            if (_status != McpTaskStatus.Working) return;
            _status = status;
            _message = message;
            _result = result;
            _error = error;
            _updatedAt = _time.GetUtcNow();
        }
    }

    /// <summary>The task as it goes over the pipe.</summary>
    public McpTaskSnapshot Snapshot()
    {
        lock (_lock)
        {
            var age = _time.GetUtcNow() - _createdAt;
            // While it works nobody knows when it will end, so this is the longest it could still take.
            var lifetime = (_status == McpTaskStatus.Working ? age + _runLimit : _updatedAt - _createdAt) + _retention;
            return new McpTaskSnapshot
            {
                TaskId         = Id,
                Status         = _status.ToString().ToLowerInvariant(),
                StatusMessage  = _message,
                CreatedAt      = _createdAt.UtcDateTime,
                LastUpdatedAt  = _updatedAt.UtcDateTime,
                TtlMs          = (long)lifetime.TotalMilliseconds,
                PollIntervalMs = (int)(age < NewFor ? FirstPollInterval : LaterPollInterval).TotalMilliseconds,
                Result         = _result,
                Error          = _error,
            };
        }
    }
}

/// <summary>An <see cref="McpTask"/> as the bridge sends it. <see cref="Result"/> and <see cref="Error"/> are what a direct call would have answered.</summary>
internal sealed record McpTaskSnapshot
{
    [JsonPropertyName("task_id")]          public required string TaskId { get; init; }
    [JsonPropertyName("status")]           public required string Status { get; init; }
    [JsonPropertyName("status_message")]   [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StatusMessage { get; init; }
    [JsonPropertyName("created_at")]       public required DateTime CreatedAt { get; init; }
    [JsonPropertyName("last_updated_at")]  public required DateTime LastUpdatedAt { get; init; }
    [JsonPropertyName("ttl_ms")]           public required long TtlMs { get; init; }
    [JsonPropertyName("poll_interval_ms")] public required int PollIntervalMs { get; init; }
    [JsonPropertyName("result")]           [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public object? Result { get; init; }
    [JsonPropertyName("error")]            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; init; }
}
