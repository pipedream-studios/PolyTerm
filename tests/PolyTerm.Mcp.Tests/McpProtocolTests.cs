using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>
/// Both kinds of MCP client on one <see cref="McpServer"/> (issue #823): modern ones, which put their protocol version
/// in every request (2026-07-28), and legacy ones, which start with <c>initialize</c> and must see no change.
/// </summary>
public sealed class McpProtocolTests
{
    private const string Modern = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";
    private const string TestExtension = "io.example/test";

    /// <summary>Sends the lines to one server and returns its answers, in order.</summary>
    private static async Task<string[]> SendAsync(McpServer server, params string[] lines)
    {
        using var stdin = new StringReader(string.Join('\n', lines));
        using var stdout = new StringWriter();
        await server.RunAsync(stdin, stdout, TestContext.Current.CancellationToken);
        return stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task<JsonElement> AskAsync(McpServer server, string line)
    {
        var answers = await SendAsync(server, line);
        return JsonDocument.Parse(answers.Should().ContainSingle().Subject).RootElement;
    }

    private static McpServer Server(FakePolyTermClient? client = null, params McpFeature[] features) => new(client ?? new(), features);

    private static FakePolyTermClient Denying() =>
        new() { ThrowOnCall = new InvalidOperationException("Denied by MCP approval policy for 'web': the user rejected the prompt.") };

    private static string Request(string method, string meta = Modern, string parameters = "") =>
        $$"""{"jsonrpc":"2.0","id":"r","method":"{{method}}","params":{ {{parameters}}"_meta":{{meta}} } }""";

    private static int ErrorCode(JsonElement answer) => answer.GetProperty("error").GetProperty("code").GetInt32();

    // ── Modern clients ────────────────────────────────────────────────────────

    [Fact]
    public async Task Discover_ListsVersionsAndCapabilities()
    {
        var answer = await AskAsync(Server(), Request("server/discover"));

        answer.GetProperty("id").GetString().Should().Be("r");
        var result = answer.GetProperty("result");
        result.GetProperty("supportedVersions").EnumerateArray().Select(v => v.GetString()).Should().Equal("2026-07-28");
        result.GetProperty("capabilities").GetRawText()
            .Should().Be("""{"tools":{},"resources":{},"extensions":{"io.modelcontextprotocol/skills":{},"io.modelcontextprotocol/tasks":{}}}""");
        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("ttlMs").GetInt64().Should().BePositive();
        result.GetProperty("cacheScope").GetString().Should().Be("public");
    }

    [Fact]
    public async Task Results_NameTheServerAndItsBuildVersion()
    {
        var answer = await AskAsync(Server(), Request("tools/call", parameters: "\"name\":\"session_list\","));

        var info = answer.GetProperty("result").GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo");
        info.GetProperty("name").GetString().Should().Be("PolyTerm");
        info.GetProperty("version").GetString().Should().Be(typeof(McpServer).Assembly.GetName().Version!.ToString(3));
    }

    [Fact]
    public async Task ToolsList_HasTheSameToolsAsForLegacyClients_InTheSameOrder_WithCacheHints()
    {
        var server = Server();
        var modern = (await AskAsync(server, Request("tools/list"))).GetProperty("result");
        var again  = (await AskAsync(server, Request("tools/list"))).GetProperty("result");
        var legacy = (await AskAsync(server, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")).GetProperty("result");

        modern.GetProperty("resultType").GetString().Should().Be("complete");
        modern.GetProperty("ttlMs").GetInt64().Should().BePositive();
        modern.GetProperty("cacheScope").GetString().Should().Be("public");
        again.GetRawText().Should().Be(modern.GetRawText());
        modern.GetProperty("tools").GetRawText().Should().Be(legacy.GetProperty("tools").GetRawText());
        legacy.EnumerateObject().Select(p => p.Name).Should().Equal("tools");
    }

    [Fact]
    public async Task ToolsCall_ReturnsACompleteResult_WithoutCacheHints()
    {
        var client = new FakePolyTermClient { OnCall = (_, _) => JsonDocument.Parse("""{"text":"hello"}""").RootElement };

        var answer = await AskAsync(Server(client), Request("tools/call", parameters: """ "name":"terminal_read","arguments":{"session_id":"x"},"""));

        var result = answer.GetProperty("result");
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Be("hello");
        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.TryGetProperty("ttlMs", out _).Should().BeFalse();
        result.TryGetProperty("isError", out _).Should().BeFalse();
        client.Calls.Should().ContainSingle().Which.Args!["session_id"].GetString().Should().Be("x");
    }

    [Fact]
    public async Task AFailedTool_IsAResultWithIsError_AndTheReasonAsText()
    {
        var answer = await AskAsync(Server(Denying()), Request("tools/call", parameters: "\"name\":\"connection_open\","));

        answer.TryGetProperty("error", out _).Should().BeFalse();
        var result = answer.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("content")[0].GetProperty("text").GetString()
            .Should().Be("Denied by MCP approval policy for 'web': the user rejected the prompt.");
    }

    [Theory]
    [InlineData("1900-01-01")]
    [InlineData("2025-11-25")] // legacy: only initialize can choose it
    [InlineData("2027-01-01")]
    public async Task AnUnsupportedVersion_IsRefused_WithTheSupportedOnes(string version)
    {
        // Without capabilities, because a version that isn't known may not have them.
        var answer = await AskAsync(Server(), Request("tools/list", $$"""{"io.modelcontextprotocol/protocolVersion":"{{version}}"}"""));

        ErrorCode(answer).Should().Be(-32022);
        var data = answer.GetProperty("error").GetProperty("data");
        data.GetProperty("supported").EnumerateArray().Select(v => v.GetString()).Should().Equal("2026-07-28");
        data.GetProperty("requested").GetString().Should().Be(version);
    }

    [Theory]
    [InlineData("tools/list", """{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}""")]
    [InlineData("tools/list", """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":[]}""")]
    [InlineData("tools/list", """{"io.modelcontextprotocol/protocolVersion":20260728,"io.modelcontextprotocol/clientCapabilities":{}}""")]
    [InlineData("tools/list", """{"io.modelcontextprotocol/clientCapabilities":{}}""")]
    [InlineData("tools/list", """{"io.modelcontextprotocol/clientInfo":{"name":"x","version":"1"}}""")]
    [InlineData("server/discover", "{}")]
    public async Task MissingRequestMetadata_IsInvalidParams(string method, string meta) =>
        ErrorCode(await AskAsync(Server(), Request(method, meta))).Should().Be(-32602);

    [Theory]
    [InlineData("ping")] // removed in 2026-07-28
    [InlineData("resources/directory/read")] // optional, and not advertised
    [InlineData("resources/templates/list")]
    [InlineData("subscriptions/listen")]
    [InlineData("tasks/list")] // not part of the Tasks extension
    public async Task AMethodThatIsNotOffered_IsNotFound(string method) =>
        ErrorCode(await AskAsync(Server(), Request(method))).Should().Be(-32601);

    [Theory]
    [InlineData("""{"id":1,"method":"tools/list","params":{"_meta":$}}""")]                 // no "jsonrpc"
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"tools/list","params":{"_meta":$}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1.5,"method":"tools/list","params":{"_meta":$}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":7,"params":{"_meta":$}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"params":{"_meta":$}}""")]
    [InlineData("""[{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":$}}]""")] // a batch
    public async Task SomethingThatIsNotARequest_IsInvalid(string line) =>
        ErrorCode(await AskAsync(Server(), line.Replace("$", Modern, StringComparison.Ordinal))).Should().Be(-32600);

    [Fact]
    public async Task InvalidJson_IsAParseError_WithNoId()
    {
        var answer = await AskAsync(Server(), "this is not { json at all");

        ErrorCode(answer).Should().Be(-32700);
        answer.TryGetProperty("id", out _).Should().BeFalse("it couldn't be read");
    }

    // ── Legacy clients ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2025-11-25", "2025-11-25")]
    [InlineData("2025-03-26", "2024-11-05")] // needs batches, which aren't supported
    [InlineData("2026-07-28", "2024-11-05")] // has no initialize
    [InlineData("1.0", "2024-11-05")]
    public async Task Initialize_AgreesToTheLegacyVersionsItSpeaks(string requested, string agreed)
    {
        var answer = await AskAsync(Server(), $$$"""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"{{{requested}}}","capabilities":{} } }""");

        var result = answer.GetProperty("result");
        result.EnumerateObject().Select(p => p.Name).Should().Equal("protocolVersion", "capabilities", "serverInfo");
        result.GetProperty("protocolVersion").GetString().Should().Be(agreed);
        result.GetProperty("capabilities").GetRawText().Should().Be("""{"tools":{}}""");
    }

    [Fact]
    public async Task LegacyToolResultsAndFailures_KeepTheirShape()
    {
        const string call = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"session_list","_meta":{"progressToken":2}}}""";

        (await SendAsync(Server(), call)).Should().Equal("""{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"{}"}]}}""");
        (await SendAsync(Server(Denying()), call)).Should().Equal(
            """{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Denied by MCP approval policy for \u0027web\u0027: the user rejected the prompt."}}""");
    }

    [Fact]
    public async Task AfterInitialize_AMessageWithNoReadableId_GetsNoAnswer()
    {
        var answers = await SendAsync(Server(),
            """{"jsonrpc":"2.0","id":0,"method":"initialize"}""",
            "this is not { json at all",
            "[]",
            """{"jsonrpc":"2.0","id":true,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":1,"method":"ping"}""");

        answers.Should().HaveCount(2, "errors without an id are new in later revisions");
        answers[1].Should().Be("""{"jsonrpc":"2.0","id":1,"result":{}}""");
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"nope"}""", -32601)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call"}""", -32602)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":[]}""", -32602)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":5}}""", -32602)]
    [InlineData("""{"jsonrpc":"2.0","id":1}""", -32600)]
    public async Task LegacyRequestsThatCannotBeServed_GetTheStandardCodes(string line, int code) =>
        ErrorCode(await AskAsync(Server(), line)).Should().Be(code);

    // ── Both ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyListedToolsCanBeCalled(bool modern)
    {
        var client = new FakePolyTermClient();

        var answer = await AskAsync(Server(client), Request("tools/call", modern ? Modern : "{}", "\"name\":\"not_a_tool\","));

        ErrorCode(answer).Should().Be(-32602);
        answer.GetProperty("error").GetProperty("message").GetString().Should().Be("Unknown tool: not_a_tool");
        client.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ASlowlyAnsweredProbe_FollowedByInitialize_IsServedAsLegacy()
    {
        // What Claude Code sends when the server takes too long to start.
        var answers = await SendAsync(Server(Denying()),
            Request("server/discover"),
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"session_list"}}""",
            Request("tools/call", parameters: "\"name\":\"session_list\","));

        answers.Should().HaveCount(4);
        answers[0].Should().Contain("supportedVersions");
        answers[1].Should().Contain("2025-11-25");
        answers[2].Should().Contain("-32000");
        answers[3].Should().Contain("isError", "each request is served by what it says itself");
    }

    // ── Extensions ────────────────────────────────────────────────────────────

    private static McpFeature Extension(McpHandler handler) => new()
    {
        Capabilities = { ["prompts"] = new { } },
        Extensions   = { [TestExtension] = new { limit = 5 } },
        Methods      = { ["test/get"] = new(handler, new McpCacheHint(TimeSpan.FromSeconds(1), Public: false)) },
    };

    [Fact]
    public async Task AnExtension_IsAdvertisedAndServed_ToModernClientsOnly()
    {
        var server = Server(null, Extension((_, _) => Task.FromResult(new Dictionary<string, object?> { ["x"] = 1 })));

        var discovered = await AskAsync(server, Request("server/discover"));
        var answer     = await AskAsync(server, Request("test/get"));
        var initialize = await AskAsync(server, """{"jsonrpc":"2.0","id":0,"method":"initialize"}""");
        var legacy     = await AskAsync(server, """{"jsonrpc":"2.0","id":1,"method":"test/get"}""");

        discovered.GetProperty("result").GetProperty("capabilities").GetRawText()
            .Should().Be("""{"tools":{},"resources":{},"prompts":{},"extensions":{"io.modelcontextprotocol/skills":{},"io.modelcontextprotocol/tasks":{},"io.example/test":{"limit":5}}}""");
        answer.GetProperty("result").GetProperty("x").GetInt32().Should().Be(1);
        answer.GetProperty("result").GetProperty("ttlMs").GetInt32().Should().Be(1000);
        answer.GetProperty("result").GetProperty("cacheScope").GetString().Should().Be("private");
        initialize.GetProperty("result").GetProperty("capabilities").GetRawText().Should().Be("""{"tools":{}}""");
        ErrorCode(legacy).Should().Be(-32601);
    }

    [Fact]
    public async Task AHandlersOwnResultTypeAndMeta_AreKept_AndNotCached()
    {
        var answer = await AskAsync(Server(null, Extension((_, _) => Task.FromResult(new Dictionary<string, object?>
        {
            ["resultType"] = "task",
            ["_meta"]      = new Dictionary<string, object?> { ["io.example/mine"] = 1 },
        }))), Request("test/get"));

        var result = answer.GetProperty("result");
        result.GetProperty("resultType").GetString().Should().Be("task");
        result.TryGetProperty("ttlMs", out _).Should().BeFalse();
        result.GetProperty("_meta").GetProperty("io.example/mine").GetInt32().Should().Be(1);
        result.GetProperty("_meta").TryGetProperty("io.modelcontextprotocol/serverInfo", out _).Should().BeTrue();
    }

    [Fact]
    public async Task AHandler_SeesWhichExtensionsThisRequestsClientSupports()
    {
        var server = Server(null, Extension((request, _) =>
        {
            request.RequireExtension(TestExtension);
            request.SupportsExtension(TestExtension, out var settings).Should().BeTrue();
            return Task.FromResult(new Dictionary<string, object?> { ["settings"] = settings.Clone() });
        }));

        var with    = await AskAsync(server, Request("test/get",
            """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.example/test":{"a":1}}}}"""));
        var without = await AskAsync(server, Request("test/get"));

        with.GetProperty("result").GetProperty("settings").GetRawText().Should().Be("""{"a":1}""");
        ErrorCode(without).Should().Be(-32021, "capabilities aren't remembered from an earlier request");
        without.GetProperty("error").GetProperty("data").GetRawText()
            .Should().Be("""{"requiredCapabilities":{"extensions":{"io.example/test":{}}}}""");
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsAnInternalError() =>
        ErrorCode(await AskAsync(Server(null, Extension((_, _) => throw new InvalidOperationException("broken"))), Request("test/get")))
            .Should().Be(-32603);
}
