using System.Security.Cryptography;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// The bridge's tasks (issue #825). In memory only: a task's result can hold anything a terminal showed, and the
/// sessions the tasks belong to end with the app anyway. Finished tasks are forgotten after <see cref="Retention"/>,
/// or sooner if room is needed for new ones. Unfinished ones are never dropped.
/// </summary>
internal sealed class McpTaskStore(TimeProvider time, int maxTasks = McpTaskStore.DefaultMaxTasks)
{
    internal const int DefaultMaxTasks = 100;

    /// <summary>How long a finished task's result is kept. Claude Code asks for at least an hour.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, McpTask> _tasks = [];

    public int Count
    {
        get { lock (_lock) { return _tasks.Count; } }
    }

    /// <summary>
    /// Adds a task that will take at most about <paramref name="runLimit"/> once it's under way. Null if every place
    /// is taken by an unfinished task.
    /// </summary>
    public McpTask? TryCreate(TimeSpan runLimit)
    {
        lock (_lock)
        {
            RemoveExpired();
            if (_tasks.Count >= maxTasks)
            {
                var oldest = _tasks.Values.Where(t => t.ExpiresAt is not null).MinBy(t => t.ExpiresAt);
                if (oldest is null) return null;
                _tasks.Remove(oldest.Id);
            }

            // 128 random bits: whoever has the ID can read the result.
            var task = new McpTask(RandomNumberGenerator.GetHexString(32, lowercase: true), time, runLimit, Retention);
            _tasks.Add(task.Id, task);
            return task;
        }
    }

    /// <summary>The task with this ID, or null if there never was one or it has been forgotten.</summary>
    public McpTask? Find(string id)
    {
        lock (_lock)
        {
            RemoveExpired();
            return _tasks.GetValueOrDefault(id);
        }
    }

    public void Remove(McpTask task)
    {
        lock (_lock) { _tasks.Remove(task.Id); }
    }

    private void RemoveExpired()
    {
        var now = time.GetUtcNow();
        foreach (var task in _tasks.Values.Where(t => t.ExpiresAt <= now).ToList())
            _tasks.Remove(task.Id);
    }
}
