using System.Text.Json;

namespace PolyTerm.Mcp.Tests;

/// <summary>Fake <see cref="IPolyTermClient"/> — lets <see cref="McpServer"/> tests run without a real named pipe or a real PolyTerm.App instance.</summary>
internal sealed class FakePolyTermClient : IPolyTermClient
{
    public List<(string Method, Dictionary<string, JsonElement>? Args)> Calls { get; } = [];

    /// <summary>If set, called to produce the result for every <see cref="CallAsync"/>. Defaults to an empty object.</summary>
    public Func<string, Dictionary<string, JsonElement>?, JsonElement>? OnCall { get; set; }

    /// <summary>If set, thrown from every <see cref="CallAsync"/> instead of returning a result.</summary>
    public Exception? ThrowOnCall { get; set; }

    /// <summary>If set, used instead of <see cref="OnCall"/>, for a call that doesn't finish straight away.</summary>
    public Func<string, Task<JsonElement>>? OnCallAsync { get; set; }

    /// <summary>If set, used instead of <see cref="OnCallAsync"/> when a test needs to observe the call's <see cref="CancellationToken"/>.</summary>
    public Func<string, CancellationToken, Task<JsonElement>>? OnCallWithTokenAsync { get; set; }

    /// <summary>The methods called with <see cref="CallAllowingTaskAsync"/>.</summary>
    public List<string> AllowedTasks { get; } = [];

    public Task<JsonElement> CallAllowingTaskAsync(string method, object? args = null, CancellationToken ct = default)
    {
        AllowedTasks.Add(method);
        return CallAsync(method, args, ct);
    }

    public Task<JsonElement> CallAsync(string method, object? args = null, CancellationToken ct = default)
    {
        var dict = args as Dictionary<string, JsonElement>;
        Calls.Add((method, dict));

        if (ThrowOnCall is not null) throw ThrowOnCall;
        if (OnCallWithTokenAsync is not null) return OnCallWithTokenAsync(method, ct);
        if (OnCallAsync is not null) return OnCallAsync(method);

        var result = OnCall?.Invoke(method, dict) ?? JsonDocument.Parse("{}").RootElement.Clone();
        return Task.FromResult(result);
    }
}
