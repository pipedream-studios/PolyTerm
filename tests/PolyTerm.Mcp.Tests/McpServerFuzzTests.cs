using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>
/// Damaged requests for <see cref="McpServer"/> (issue #770): whatever a client sends, every answer is one line of JSON
/// and the next request is still answered.
/// </summary>
public sealed class McpServerFuzzTests(ITestOutputHelper output)
{
    [Fact]
    public void Requests()
    {
        string[] requests =
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
            """{"jsonrpc":"2.0","id":"a","method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"terminal_read","arguments":{"session_id":"x","lines":50}}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""",
            """{"jsonrpc":"2.0","id":3,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"extensions":{}}}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"terminal_read","_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""",
        ];
        var samples = requests.Append(string.Join('\n', requests)).Select(Encoding.UTF8.GetBytes).ToList();
        using var result = JsonDocument.Parse("""{"text":"done","exit_code":0,"approval":{"policy":"Prompt","decided_by":"user"}}""");

        Fuzzer.Run("MCP requests", samples, 4000, bytes =>
        {
            var server = new McpServer(new FakePolyTermClient { OnCall = (_, _) => result.RootElement });
            using var stdin = new StringReader(Encoding.UTF8.GetString(bytes) + "\n{\"jsonrpc\":\"2.0\",\"id\":\"last\",\"method\":\"ping\"}\n");
            using var stdout = new StringWriter();
            server.RunAsync(stdin, stdout, TestContext.Current.CancellationToken).GetAwaiter().GetResult();

            var answers = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var answer in answers) JsonDocument.Parse(answer).Dispose();
            answers.Should().Contain("""{"jsonrpc":"2.0","id":"last","result":{}}""");
            return answers.Any(answer => answer.Contains("\"result\"", StringComparison.Ordinal) && !answer.Contains("\"last\"", StringComparison.Ordinal));
        }, output,
        ["null", "true", "{}", "[]", "[", "{", "\\ud800", "\\u0000", "1e999", "\"id\":", "\"method\":", "\"params\":", "\"name\":", "\"arguments\":", "\"requestId\":", "tools/call", "ping", "\n", "\r"]);
    }
}
