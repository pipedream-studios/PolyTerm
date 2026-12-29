using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>The Tasks extension (issue #825): what goes to PolyTerm and what the client gets, for each kind of client.</summary>
public sealed class McpTasksTests
{
    private const string Capable = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}""";
    private const string Incapable = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";

    private static string Bridge(string status, string more = "") => $$"""
        {"task":{"task_id":"abc","status":"{{status}}","created_at":"2026-12-28T09:00:00Z","last_updated_at":"2026-12-28T09:01:00Z","ttl_ms":7200000,"poll_interval_ms":2000{{more}} } }
        """;

    private static FakePolyTermClient Answering(string json) => new() { OnCall = (_, _) => JsonDocument.Parse(json).RootElement.Clone() };

    private static async Task<JsonElement> AskAsync(FakePolyTermClient client, string method, string parameters, string? meta = Capable)
    {
        var metaPart = meta is null ? "" : $",\"_meta\":{meta}";
        using var stdin = new StringReader($$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{ {{parameters}}{{metaPart}} } }""");
        using var stdout = new StringWriter();
        await new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(stdout.ToString()).RootElement;
    }

    private static Task<JsonElement> ExecuteAsync(FakePolyTermClient client, string? meta = Capable, string name = "terminal_execute") =>
        AskAsync(client, "tools/call", $$""" "name":"{{name}}","arguments":{"session_id":"x","command":"make"} """, meta);

    private static Task<JsonElement> TaskAsync(FakePolyTermClient client, string method = "tasks/get", string? meta = Capable) =>
        AskAsync(client, method, """ "taskId":"abc" """, meta);

    private static JsonElement Error(JsonElement answer) => answer.GetProperty("error");

    [Theory]
    [InlineData("terminal_execute")]
    [InlineData("connection_open")]
    [InlineData("connection_create")]
    public async Task ALongCommandOrConnect_IsAnsweredWithATask(string tool)
    {
        var client = Answering(Bridge("working", ""","status_message":"Running." """));

        var result = (await ExecuteAsync(client, name: tool)).GetProperty("result");

        client.AllowedTasks.Should().Equal(tool);
        result.GetProperty("resultType").GetString().Should().Be("task");
        result.GetProperty("taskId").GetString().Should().Be("abc");
        result.GetProperty("status").GetString().Should().Be("working");
        result.GetProperty("statusMessage").GetString().Should().Be("Running.");
        result.GetProperty("createdAt").GetString().Should().Be("2026-12-28T09:00:00Z");
        result.GetProperty("lastUpdatedAt").GetString().Should().Be("2026-12-28T09:01:00Z");
        result.GetProperty("ttlMs").GetInt64().Should().Be(7200000);
        result.GetProperty("pollIntervalMs").GetInt32().Should().Be(2000);
        result.TryGetProperty("content", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AQuickCommand_OrAnOlderPolyTerm_AnswersAsAlways()
    {
        var result = (await ExecuteAsync(Answering("""{"text":"ok","exit_code":0,"timed_out":false}"""))).GetProperty("result");

        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Be("ok\n[exit code 0]");

        result = (await ExecuteAsync(Answering("""{"session_id":"s1","state":"Connected"}"""), name: "connection_open")).GetProperty("result");
        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("s1");
    }

    [Theory]
    [InlineData(null, "terminal_execute")]      // legacy
    [InlineData(Incapable, "terminal_execute")] // modern, but this request doesn't say it knows tasks
    [InlineData(null, "connection_open")]
    [InlineData(Incapable, "connection_open")]
    [InlineData(null, "connection_create")]
    [InlineData(Capable, "connection_close")]
    public async Task OtherCalls_NeverAllowATask(string? meta, string tool)
    {
        var client = Answering("""{"text":"ok"}""");

        await ExecuteAsync(client, meta, tool);

        client.Calls.Should().ContainSingle();
        client.AllowedTasks.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_WhileWorking_HasNoResult()
    {
        var client = Answering(Bridge("working"));

        var result = (await TaskAsync(client)).GetProperty("result");

        client.Calls.Should().ContainSingle().Which.Args!["task_id"].GetString().Should().Be("abc");
        client.Calls[0].Method.Should().Be("task_get");
        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("status").GetString().Should().Be("working");
        result.TryGetProperty("result", out _).Should().BeFalse();
        result.TryGetProperty("statusMessage", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ACompletedTask_HasWhatADirectCallAnswers()
    {
        const string outcome = """{"text":"half","exit_code":3,"timed_out":false,"approval":{"policy":"Prompt","decided_by":"user"}}""";

        var direct  = (await ExecuteAsync(Answering(outcome))).GetProperty("result").GetProperty("content").GetRawText();
        var task    = (await TaskAsync(Answering(Bridge("completed", $",\"result\":{outcome}")))).GetProperty("result");

        task.GetProperty("status").GetString().Should().Be("completed");
        task.GetProperty("result").GetProperty("content").GetRawText().Should().Be(direct).And.Contain("[exit code 3]").And.Contain("decided_by=user");
    }

    [Fact]
    public async Task ADenial_IsACompletedTask_WhoseResultIsAnErrorWithTheReason()
    {
        var task = (await TaskAsync(Answering(Bridge("completed", ""","error":"Denied: the user rejected it." """)))).GetProperty("result");

        task.GetProperty("status").GetString().Should().Be("completed", "failed is only for JSON-RPC errors");
        task.GetProperty("result").GetProperty("isError").GetBoolean().Should().BeTrue();
        task.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().Should().Be("Denied: the user rejected it.");
    }

    [Theory]
    [InlineData("tasks/cancel", "task_cancel")]
    [InlineData("tasks/update", "task_get")]
    public async Task CancelAndUpdate_AreAcknowledged(string method, string bridgeMethod)
    {
        var client = Answering(Bridge("working"));

        var result = (await TaskAsync(client, method)).GetProperty("result");

        client.Calls.Should().ContainSingle().Which.Method.Should().Be(bridgeMethod);
        client.Calls[0].Args!.ContainsKey("peek").Should().Be(method == "tasks/update", "its answer doesn't tell the client the outcome");
        result.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("resultType", "_meta");
        result.GetProperty("resultType").GetString().Should().Be("complete");
    }

    [Theory]
    [InlineData("tasks/get")]
    [InlineData("tasks/cancel")]
    [InlineData("tasks/update")]
    public async Task ATaskThatIsNotThere_IsInvalidParams(string method)
    {
        Error(await TaskAsync(Answering("""{"task":null}"""), method)).GetProperty("code").GetInt32().Should().Be(-32602);
        Error(await AskAsync(Answering("{}"), method, """ "taskId":7 """)).GetProperty("code").GetInt32().Should().Be(-32602);

        var older = new FakePolyTermClient { ThrowOnCall = new InvalidOperationException("Unknown method 'task_get'.") };
        Error(await TaskAsync(older, method)).GetProperty("code").GetInt32().Should().Be(-32602);
    }

    [Fact]
    public async Task IfPolyTermCannotBeAsked_TheTaskIsNotReportedAsGone()
    {
        var client = new FakePolyTermClient { ThrowOnCall = new InvalidOperationException("Rate limit exceeded") };

        Error(await TaskAsync(client)).GetProperty("code").GetInt32().Should().Be(-32603, "the client then asks again");
    }

    [Theory]
    [InlineData(Incapable, -32021)]
    [InlineData(null, -32601)]
    public async Task ClientsThatDidNotDeclareTasks_CannotUseTheMethods(string? meta, int code)
    {
        foreach (var method in new[] { "tasks/get", "tasks/cancel", "tasks/update" })
        {
            var client = Answering(Bridge("working"));
            var error = Error(await TaskAsync(client, method, meta));
            error.GetProperty("code").GetInt32().Should().Be(code);
            if (code == -32021)
                error.GetProperty("data").GetRawText().Should().Be("""{"requiredCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}""");
            client.Calls.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ALegacyClient_IsNotToldAboutTasks()
    {
        var answer = await AskAsync(new(), "initialize", """ "protocolVersion":"2025-11-25" """, meta: null);

        answer.GetProperty("result").GetProperty("capabilities").GetRawText().Should().Be("""{"tools":{}}""");
    }
}
