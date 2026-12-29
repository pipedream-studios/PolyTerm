using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>The skill as a client gets it from <see cref="McpServer"/>, through MCP's Skills extension (issue #824).</summary>
public sealed class SkillsFeatureTests
{
    private const string PolyTermUri = "skill://polyterm/SKILL.md";

    private static async Task<JsonElement> AskAsync(string method, object? uri = null, bool modern = true)
    {
        var parameters = new Dictionary<string, object>();
        if (uri is not null) parameters["uri"] = uri;
        if (modern)
            parameters["_meta"] = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"]    = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
            };

        using var stdin  = new StringReader(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }));
        using var stdout = new StringWriter();
        await new McpServer(new FakePolyTermClient()).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(stdout.ToString()).RootElement;
    }

    private static async Task<JsonElement> ResultAsync(string method, object? uri = null) =>
        (await AskAsync(method, uri)).GetProperty("result");

    [Fact]
    public async Task SkillsList_HasTheSkill_WithItsFrontmatterAsWritten()
    {
        var skill = (await ResultAsync("skills/list")).GetProperty("skills").EnumerateArray().Should().ContainSingle().Subject;

        skill.EnumerateObject().Select(p => p.Name).Should().Equal("uri", "frontmatter", "resources");
        skill.GetProperty("uri").GetString().Should().Be(PolyTermUri);
        var text = (await ResultAsync("resources/read", PolyTermUri)).GetProperty("contents")[0].GetProperty("text").GetString()!;
        text.Should().StartWith("---\n" + string.Concat(skill.GetProperty("frontmatter").EnumerateObject()
            .Select(p => $"{p.Name}: {p.Value.GetString()}\n")) + "---\n");
    }

    /// <summary>What a client checks before it uses a file.</summary>
    [Fact]
    public async Task EveryListedFile_IsServedWithTheListedDigestAndSize()
    {
        var files = (await ResultAsync("skills/list")).GetProperty("skills").EnumerateArray()
            .SelectMany(s => s.GetProperty("resources").EnumerateArray()).ToList();

        files.Select(f => f.GetProperty("uri").GetString()).Should().Contain(PolyTermUri);
        foreach (var file in files)
        {
            var uri     = file.GetProperty("uri").GetString()!;
            var content = (await ResultAsync("resources/read", uri)).GetProperty("contents").EnumerateArray().Should().ContainSingle().Subject;

            content.GetProperty("uri").GetString().Should().Be(uri);
            content.GetProperty("mimeType").GetString().Should().Be("text/markdown");
            var bytes = Encoding.UTF8.GetBytes(content.GetProperty("text").GetString()!);
            file.GetProperty("size").GetInt64().Should().Be(bytes.Length);
            file.GetProperty("digest").GetString().Should().Be("sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
    }

    [Fact]
    public async Task SkillsGet_GivesTheSameEntryAsTheList()
    {
        var listed = (await ResultAsync("skills/list")).GetProperty("skills")[0];
        var got    = (await ResultAsync("skills/get", PolyTermUri)).GetProperty("skill");

        got.GetRawText().Should().Be(listed.GetRawText());
    }

    [Fact]
    public async Task ResourcesList_NamesAndDescribesTheSkill()
    {
        var resource = (await ResultAsync("resources/list")).GetProperty("resources").EnumerateArray().Should().ContainSingle().Subject;

        resource.GetProperty("uri").GetString().Should().Be(PolyTermUri);
        resource.GetProperty("name").GetString().Should().Be("polyterm");
        resource.GetProperty("description").GetString().Should().Be(SkillCatalog.Embedded.Skills[0].Description);
        resource.GetProperty("mimeType").GetString().Should().Be("text/markdown");
    }

    [Theory]
    [InlineData("skills/list")]
    [InlineData("skills/get")]
    [InlineData("resources/list")]
    [InlineData("resources/read")]
    public async Task Results_AreComplete_AndNotToBeKept(string method)
    {
        var result = await ResultAsync(method, PolyTermUri);

        result.GetProperty("resultType").GetString().Should().Be("complete");
        result.GetProperty("ttlMs").GetInt64().Should().Be(0, "a listing from before an update wouldn't match the new files");
        result.GetProperty("cacheScope").GetString().Should().Be("public");
    }

    [Theory]
    [InlineData("skills/get", "skill://polyterm")]
    [InlineData("skills/get", "skill://other/SKILL.md")]
    [InlineData("resources/read", "skill://polyterm")]
    [InlineData("resources/read", "file:///etc/passwd")]
    [InlineData("resources/read", 5)]
    [InlineData("resources/read", null)]
    [InlineData("skills/get", null)]
    public async Task AnUnknownOrMissingUri_IsInvalidParams(string method, object? uri)
    {
        var error = (await AskAsync(method, uri)).GetProperty("error");

        error.GetProperty("code").GetInt32().Should().Be(-32602);
        if (uri is string) error.GetProperty("data").GetProperty("uri").GetString().Should().Be((string)uri);
    }

    [Theory]
    [InlineData("skills/list")]
    [InlineData("resources/list")]
    [InlineData("resources/read")]
    public async Task LegacyClients_AreNotServedSkills(string method) =>
        (await AskAsync(method, PolyTermUri, modern: false)).GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32601);
}
