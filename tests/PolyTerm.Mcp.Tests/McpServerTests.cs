using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>
/// Covers <see cref="McpServer"/> end-to-end over real <see cref="TextReader"/>/<see cref="TextWriter"/>
/// streams (the same API it's actually driven with via stdin/stdout in <c>Program.cs</c>) against a
/// <see cref="FakePolyTermClient"/> — no real named pipe or PolyTerm.App instance needed. This is
/// PolyTerm.Mcp's first test coverage of any kind: the actual client-facing MCP protocol layer
/// (JSON-RPC framing, the tools/list schema, tools/call dispatch, image-vs-text content-block choice)
/// had zero automated tests before this, despite being the surface any real MCP client (Claude Code,
/// etc.) actually talks to.
/// </summary>
public sealed class McpServerTests
{
    private static async Task<string> RunOneRequestAsync(McpServer server, object request)
    {
        var input = JsonSerializer.Serialize(request) + "\n";
        using var stdin = new StringReader(input);
        using var stdout = new StringWriter();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // RunAsync's loop exits naturally once ReadLineAsync returns null (StringReader is exhausted
        // after the one line) — no need for the token to actually fire for a well-behaved single request.
        await server.RunAsync(stdin, stdout, cts.Token);

        return stdout.ToString();
    }

    private static async Task<JsonDocument> RunAndParseAsync(McpServer server, object request)
    {
        var output = await RunOneRequestAsync(server, request);
        return JsonDocument.Parse(output.Trim());
    }

    [Fact]
    public async Task Initialize_ReturnsProtocolVersionAndServerInfo()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "initialize" });

        doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString().Should().Be("2024-11-05");
        doc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().Should().Be("PolyTerm");
    }

    [Fact]
    public async Task Ping_ReturnsEmptyResult()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "ping" });

        doc.RootElement.GetProperty("id").GetInt32().Should().Be(1);
        doc.RootElement.TryGetProperty("result", out _).Should().BeTrue();
    }

    [Fact]
    public async Task ToolsList_IncludesEveryToolName_IncludingFramebufferTools()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var names = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();

        names.Should().Contain([
            "session_list", "connection_list", "connection_open", "connection_create", "connection_close",
            "terminal_read", "terminal_execute", "terminal_send_keys",
            "sftp_list", "sftp_read", "sftp_write", "sftp_delete", "sftp_rename",
            "framebuffer_screenshot", "framebuffer_click", "framebuffer_type", "framebuffer_key", "framebuffer_resize",
            "webview_get_url", "webview_navigate", "webview_invoke_script",
        ]);
        names.Should().NotContain("webview_screenshot", "WebSurface can't take one yet");
    }

    [Fact]
    public async Task ToolsList_FramebufferClick_DeclaresXYAndButtonProperties()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var click = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Single(t => t.GetProperty("name").GetString() == "framebuffer_click");

        var props = click.GetProperty("inputSchema").GetProperty("properties");
        props.TryGetProperty("x", out _).Should().BeTrue();
        props.TryGetProperty("y", out _).Should().BeTrue();
        props.TryGetProperty("button", out _).Should().BeTrue();
        props.GetProperty("x").GetProperty("type").GetString().Should().Be("integer");
    }

    [Fact]
    public async Task ToolsList_FramebufferResize_DescribesVncSupportRdpExclusionAndApproval()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var resize = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Single(t => t.GetProperty("name").GetString() == "framebuffer_resize");

        var description = resize.GetProperty("description").GetString()!;
        description.Should().Contain("VNC");
        description.Should().Contain("Not supported for RDP");
        description.Should().Contain("approval");
    }

    [Theory]
    [InlineData("webview_navigate", "url")]
    [InlineData("webview_invoke_script", "script")]
    public async Task ToolsList_WebToolsThatChangeThings_DeclareTheirParameterAndMentionApproval(string name, string parameter)
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var tool = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);

        tool.GetProperty("description").GetString().Should().Contain("May require human approval");
        var schema = tool.GetProperty("inputSchema");
        schema.GetProperty("properties").GetProperty(parameter).GetProperty("type").GetString().Should().Be("string");
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().Equal(parameter);
    }

    [Fact]
    public async Task ToolsList_SessionTools_AdvertiseIdAliasAndRequireOnlyTheOtherParams()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var exec = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Single(t => t.GetProperty("name").GetString() == "terminal_execute");

        var schema = exec.GetProperty("inputSchema");
        schema.GetProperty("properties").TryGetProperty("session_id", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("id", out _).Should().BeTrue();
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString())
            .Should().BeEquivalentTo(["command"]);
    }

    /// <summary>So that PolyTerm can leave them out of its log (issue #831).</summary>
    [Fact]
    public async Task ToolsList_EveryToolThatSendsText_TakesSecrets()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Where(t => t.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("secrets", out _)).ToList();
        tools.Select(t => t.GetProperty("name").GetString()).Should().BeEquivalentTo(
            "terminal_execute", "terminal_send_keys", "sftp_write", "framebuffer_type", "framebuffer_key", "webview_navigate", "webview_invoke_script");
        foreach (var schema in tools.Select(t => t.GetProperty("inputSchema")))
        {
            var secrets = schema.GetProperty("properties").GetProperty("secrets");
            secrets.GetProperty("type").GetString().Should().Be("array");
            secrets.GetProperty("items").GetProperty("type").GetString().Should().Be("string");
            schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().NotContain("secrets");
        }
    }

    [Fact]
    public async Task ToolsCall_ForwardsMethodAndArguments_ToTheClient()
    {
        var client = new FakePolyTermClient();
        var server = new McpServer(client);

        await RunOneRequestAsync(server, new
        {
            id = 1,
            method = "tools/call",
            @params = new { name = "terminal_execute", arguments = new { session_id = "abc-123", command = "ls" } },
        });

        client.Calls.Should().ContainSingle();
        client.Calls[0].Method.Should().Be("terminal_execute");
        client.Calls[0].Args!["session_id"].GetString().Should().Be("abc-123");
        client.Calls[0].Args!["command"].GetString().Should().Be("ls");
    }

    [Fact]
    public async Task ToolsCall_ReturnsTextContent_WhenTheResultHasATextField()
    {
        var client = new FakePolyTermClient { OnCall = (_, _) => JsonDocument.Parse("""{"text":"hello world"}""").RootElement.Clone() };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "terminal_read" } });

        var content = doc.RootElement.GetProperty("result").GetProperty("content")[0];
        content.GetProperty("type").GetString().Should().Be("text");
        content.GetProperty("text").GetString().Should().Be("hello world");
    }

    [Theory]
    [InlineData("""{"text":"ls: cannot access 'x'","exit_code":2,"timed_out":false,"shell":"posix"}""", "ls: cannot access 'x'\n[exit code 2]")]
    [InlineData("""{"text":"","exit_code":0,"timed_out":false,"shell":"posix"}""", "[exit code 0]")]
    [InlineData("""{"text":"[sudo] password for rob: ","exit_code":null,"timed_out":true,"shell":"posix"}""",
                "[sudo] password for rob: \n[timed out - the command may still be running or waiting for input; see terminal_read / terminal_send_keys]")]
    [InlineData("""{"text":"router# ","exit_code":null,"timed_out":false,"shell":"unknown"}""", "router# ")]
    [InlineData("""{"text":"half","exit_code":null,"timed_out":false,"interrupted":"session_closed","shell":"posix"}""",
                "half\n[the session closed before the command was seen to finish]")]
    [InlineData("""{"text":"half","exit_code":null,"timed_out":false,"interrupted":"ctrl_c","shell":"posix"}""",
                "half\n[Ctrl+C was sent to the terminal, so PolyTerm stopped waiting - see terminal_read for whether the command stopped]")]
    public async Task ToolsCall_TerminalExecute_AppendsTheExitCodeOrTimeoutToTheText(string json, string expected)
    {
        var client = new FakePolyTermClient { OnCall = (_, _) => JsonDocument.Parse(json).RootElement.Clone() };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "terminal_execute" } });

        doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"text":"ok","exit_code":0,"timed_out":false,"shell":"posix","approval":{"policy":"Prompt","decided_by":"user"}}""",
                "ok\n[exit code 0]\n[approval: policy=Prompt, decided_by=user]")]
    [InlineData("""{"text":"","exit_code":0,"timed_out":false,"shell":"posix","approval":{"policy":"Allow","decided_by":"policy"}}""",
                "[exit code 0]\n[approval: policy=Allow, decided_by=policy]")]
    public async Task ToolsCall_TerminalExecute_AppendsHowItWasApproved(string json, string expected)
    {
        var client = new FakePolyTermClient { OnCall = (_, _) => JsonDocument.Parse(json).RootElement.Clone() };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "terminal_execute" } });

        doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task ToolsCall_FallsBackToRawJson_WhenTheResultHasNoTextField()
    {
        var client = new FakePolyTermClient { OnCall = (_, _) => JsonDocument.Parse("""{"ok":true,"path":"/etc"}""").RootElement.Clone() };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "sftp_delete" } });

        var content = doc.RootElement.GetProperty("result").GetProperty("content")[0];
        content.GetProperty("type").GetString().Should().Be("text");
        content.GetProperty("text").GetString().Should().Contain("\"ok\":true");
    }

    [Fact]
    public async Task ToolsCall_ReturnsAnImageContentBlock_ForFramebufferScreenshot()
    {
        const string fakeBase64 = "aGVsbG8="; // "hello", doesn't need to be a real PNG for this test
        var client = new FakePolyTermClient
        {
            OnCall = (_, _) => JsonDocument.Parse($$"""{"image_base64":"{{fakeBase64}}","width":100,"height":50}""").RootElement.Clone(),
        };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "framebuffer_screenshot" } });

        var content = doc.RootElement.GetProperty("result").GetProperty("content")[0];
        content.GetProperty("type").GetString().Should().Be("image");
        content.GetProperty("data").GetString().Should().Be(fakeBase64);
        content.GetProperty("mimeType").GetString().Should().Be("image/png");
    }

    [Fact]
    public async Task Notification_WithNoId_ProducesNoResponse()
    {
        var server = new McpServer(new FakePolyTermClient());

        var output = await RunOneRequestAsync(server, new { method = "ping" }); // no "id" — a notification

        output.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownMethod_ReturnsAJsonRpcError_NotACrash()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "not_a_real_method" });

        doc.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Contain("Method not found");
    }

    [Fact]
    public async Task ClientThrows_ReturnsAJsonRpcError_NotACrash()
    {
        var client = new FakePolyTermClient { ThrowOnCall = new InvalidOperationException("Denied by MCP approval policy.") };
        var server = new McpServer(client);

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/call", @params = new { name = "connection_open" } });

        doc.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("Denied by MCP approval policy.");
    }

    [Fact]
    public async Task ToolsList_MarksOnlyTheToolsThatChangeNothingAsReadOnly()
    {
        var server = new McpServer(new FakePolyTermClient());

        using var doc = await RunAndParseAsync(server, new { id = 1, method = "tools/list" });

        var readOnly = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Where(t => t.TryGetProperty("annotations", out var a) && a.GetProperty("readOnlyHint").GetBoolean())
            .Select(t => t.GetProperty("name").GetString());

        readOnly.Should().BeEquivalentTo(
            ["session_list", "connection_list", "terminal_read", "sftp_list", "sftp_read", "framebuffer_screenshot", "webview_get_url"]);
    }

    /// <summary>stdin that delivers lines when the test sends them, and ends when the test says so.</summary>
    private sealed class LiveInput : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Send(object request) => _lines.Writer.TryWrite(JsonSerializer.Serialize(request));

        public void End() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    /// <summary>stdout that hands each response line to the test as it's written.</summary>
    private sealed class LiveOutput : TextWriter
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            _lines.Writer.TryWrite(buffer.ToString());
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public bool HasPendingOutput => _lines.Reader.TryPeek(out _);

        public async Task<int> NextIdAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var doc = JsonDocument.Parse(await _lines.Reader.ReadAsync(cts.Token));
            return doc.RootElement.GetProperty("id").GetInt32();
        }
    }

    private static object ToolCall(int id, string name) => new { id, method = "tools/call", @params = new { name } };

    private static JsonElement EmptyResult() => JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public async Task WhileAToolCallRuns_LaterRequestsAreAnswered()
    {
        var slow = new TaskCompletionSource<JsonElement>();
        var client = new FakePolyTermClient
        {
            OnCallAsync = method => method == "connection_open" ? slow.Task : Task.FromResult(EmptyResult()),
        };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(ToolCall(1, "connection_open"));
        stdin.Send(ToolCall(2, "session_list"));
        stdin.Send(new { id = 3, method = "ping" });

        (await stdout.NextIdAsync()).Should().Be(2);
        (await stdout.NextIdAsync()).Should().Be(3);

        slow.SetResult(EmptyResult());
        (await stdout.NextIdAsync()).Should().Be(1);

        stdin.End();
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ToolCalls_ReachTheClient_InTheOrderTheyWereRead()
    {
        // None finishes until all have been made, so each one has to be started before the one ahead completes.
        var release = new TaskCompletionSource<JsonElement>();
        var client = new FakePolyTermClient { OnCallAsync = _ => release.Task };
        var numbers = Enumerable.Range(1, 50).ToArray();
        var input = string.Concat(numbers.Select(i => JsonSerializer.Serialize(
            new { id = i, method = "tools/call", @params = new { name = "terminal_read", arguments = new { lines = i } } }) + "\n"));

        var running = new McpServer(client).RunAsync(new StringReader(input), new StringWriter(), TestContext.Current.CancellationToken);
        release.SetResult(EmptyResult());
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        client.Calls.Select(c => c.Args!["lines"].GetInt32()).Should().Equal(numbers);
    }

    [Fact]
    public async Task WhenInputEnds_RunningCallsAreStillAnswered()
    {
        var slow = new TaskCompletionSource<JsonElement>();
        var client = new FakePolyTermClient { OnCallAsync = _ => slow.Task };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(ToolCall(1, "terminal_execute"));
        stdin.End();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        running.IsCompleted.Should().BeFalse();

        slow.SetResult(EmptyResult());
        (await stdout.NextIdAsync()).Should().Be(1);
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NotificationsCancelled_CancelsInFlightToolCall_AndProducesNoResponse()
    {
        var started   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakePolyTermClient
        {
            OnCallWithTokenAsync = async (method, ct) =>
            {
                if (method != "connection_open") return EmptyResult();
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return EmptyResult();
            },
        };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(ToolCall(1, "connection_open"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdin.Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 1, reason = "user cancelled" } });
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // A later call proves only the cancelled request was suppressed and the server keeps working.
        stdin.Send(new { id = 2, method = "ping" });
        (await stdout.NextIdAsync()).Should().Be(2);

        stdin.End();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NotificationsCancelled_SupportsStringRequestIds()
    {
        var started   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakePolyTermClient
        {
            OnCallWithTokenAsync = async (_, ct) =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return EmptyResult();
            },
        };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(new { id = "req-abc", method = "tools/call", @params = new { name = "terminal_execute" } });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdin.Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = "req-abc" } });
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdin.Send(new { id = 99, method = "ping" });
        (await stdout.NextIdAsync()).Should().Be(99);

        stdin.End();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NotificationsCancelled_OnlyCancelsTheNamedRequest_NotOtherInFlightRequests()
    {
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease  = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount   = 0;

        var client = new FakePolyTermClient
        {
            OnCallWithTokenAsync = async (method, ct) =>
            {
                if (Interlocked.Increment(ref startedCount) == 2)
                    bothStarted.TrySetResult();

                if (method == "connection_open")
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { firstCancelled.TrySetResult(); throw; }
                }
                return await secondRelease.Task.WaitAsync(ct);
            },
        };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(ToolCall(1, "connection_open"));
        stdin.Send(ToolCall(2, "terminal_read"));
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdin.Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 1 } });
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        secondRelease.SetResult(EmptyResult());
        (await stdout.NextIdAsync()).Should().Be(2);

        stdin.End();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NotificationsCancelled_ForUnknownOrFinishedRequest_IsIgnored()
    {
        var server = new McpServer(new FakePolyTermClient());
        var input = string.Join("\n",
            JsonSerializer.Serialize(new { id = 1, method = "ping" }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 1 } }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 999 } }),
            JsonSerializer.Serialize(new { id = 2, method = "ping" })) + "\n";
        using var stdin = new StringReader(input);
        using var stdout = new StringWriter();

        await server.RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        var ids = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("id").GetInt32())
            .ToArray();
        ids.Should().BeEquivalentTo([1, 2]);
    }

    [Fact]
    public async Task NotificationsCancelled_SuppressesResponse_EvenIfCallReturnsNormallyAfterCancel()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakePolyTermClient
        {
            OnCallWithTokenAsync = async (_, _) =>
            {
                // Deliberately ignores ct and returns a normal result after the cancel arrives.
                started.TrySetResult();
                return await release.Task;
            },
        };
        var stdin = new LiveInput();
        var stdout = new LiveOutput();
        var running = new McpServer(client).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        stdin.Send(ToolCall(1, "sftp_write"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdin.Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 1 } });
        // Send ping after cancel so we know the read loop processed notifications/cancelled before releasing.
        stdin.Send(new { id = 2, method = "ping" });
        (await stdout.NextIdAsync()).Should().Be(2);

        release.SetResult(EmptyResult());
        stdin.End();
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        stdout.HasPendingOutput.Should().BeFalse("no response should be sent for a cancelled request");
    }
}
