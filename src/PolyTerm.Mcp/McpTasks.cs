using System.Text.Json;

namespace PolyTerm.Mcp;

/// <summary>
/// The Tasks extension (issue #825): a tool call that takes long can be answered with a task, which the client then
/// asks about. PolyTerm.App has the tasks. This only translates, so a task outlives this process and the pipe.
/// </summary>
internal static class McpTasks
{
    public const string Extension = "io.modelcontextprotocol/tasks";

    /// <summary>The <c>resultType</c> of an answer that is a task instead of the tool's result.</summary>
    private const string TaskResult = "task";

    public static McpFeature Feature(IPolyTermClient client) => new()
    {
        Extensions = { [Extension] = new { } },
        Methods =
        {
            ["tasks/get"]    = new(async (request, ct) => Detailed(await FindAsync(client, "task_get", request, ct).ConfigureAwait(false))),
            ["tasks/cancel"] = new(async (request, ct) => await AcknowledgeAsync(client, "task_cancel", request, ct).ConfigureAwait(false)),
            // For answers to a task's questions. PolyTerm's tasks never ask any, because approvals are only given in
            // the app, and answers nobody asked for are to be ignored. Only a peek, as the client isn't told the outcome.
            ["tasks/update"] = new(async (request, ct) => await AcknowledgeAsync(client, "task_get", request, ct, peek: true).ConfigureAwait(false)),
        },
    };

    /// <summary>The answer to a tool call that PolyTerm answered with a task, or null if it answered directly.</summary>
    public static Dictionary<string, object?>? Created(JsonElement bridgeResult)
    {
        var task = McpRequestContext.Property(bridgeResult, "task");
        if (task.ValueKind != JsonValueKind.Object) return null;

        var result = Fields(task);
        result["resultType"] = TaskResult;
        return result;
    }

    private static async Task<Dictionary<string, object?>> AcknowledgeAsync(IPolyTermClient client, string method, McpRequestContext request, CancellationToken ct, bool peek = false)
    {
        await FindAsync(client, method, request, ct, peek).ConfigureAwait(false);
        return [];
    }

    /// <summary>Calls one of the bridge's task methods for the task the request names.</summary>
    /// <exception cref="McpException">The client doesn't support tasks, or there's no such task (any more).</exception>
    private static async Task<JsonElement> FindAsync(IPolyTermClient client, string method, McpRequestContext request, CancellationToken ct, bool peek = false)
    {
        request.RequireExtension(Extension);
        var id = McpRequestContext.AsString(McpRequestContext.Property(request.Params, "taskId"))
            ?? throw new McpException(McpErrorCode.InvalidParams, $"{request.Method} needs a \"taskId\"");

        var args = new Dictionary<string, JsonElement> { ["task_id"] = JsonSerializer.SerializeToElement(id) };
        if (peek) args["peek"] = JsonSerializer.SerializeToElement(true);

        JsonElement answer;
        try
        {
            answer = await client.CallAsync(method, args, ct).ConfigureAwait(false);
        }
        // A PolyTerm from before it had tasks, started since this one was created.
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Unknown method", StringComparison.Ordinal))
        {
            answer = default;
        }

        var task = McpRequestContext.Property(answer, "task");
        return task.ValueKind == JsonValueKind.Object
            ? task
            : throw new McpException(McpErrorCode.InvalidParams, "Task not found. It may have expired, or PolyTerm may have been restarted.");
    }

    /// <summary>The task with its outcome, which is what the tool call itself would have been answered with.</summary>
    private static Dictionary<string, object?> Detailed(JsonElement task)
    {
        var result = Fields(task);
        if (McpRequestContext.Property(task, "result") is { ValueKind: JsonValueKind.Object } outcome)
            result["result"] = McpServer.ToolResult(outcome);
        // "completed" and not "failed": that's for JSON-RPC errors, and a tool that fails is a result with isError.
        else if (McpRequestContext.AsString(McpRequestContext.Property(task, "error")) is { } error)
            result["result"] = McpServer.ToolFailure(error);
        return result;
    }

    private static Dictionary<string, object?> Fields(JsonElement task)
    {
        var fields = new Dictionary<string, object?>
        {
            ["taskId"]         = task.GetProperty("task_id"),
            ["status"]         = task.GetProperty("status"),
            ["createdAt"]      = task.GetProperty("created_at"),
            ["lastUpdatedAt"]  = task.GetProperty("last_updated_at"),
            ["ttlMs"]          = task.GetProperty("ttl_ms"),
            ["pollIntervalMs"] = task.GetProperty("poll_interval_ms"),
        };
        if (task.TryGetProperty("status_message", out var message)) fields["statusMessage"] = message;
        return fields;
    }
}
