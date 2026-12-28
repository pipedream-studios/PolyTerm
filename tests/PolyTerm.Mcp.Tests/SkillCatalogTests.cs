using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>Covers <see cref="SkillCatalog"/> and the skill built into <c>polyterm-mcp</c> (issue #824).</summary>
public sealed partial class SkillCatalogTests
{
    private const string PolyTermUri = "skill://polyterm/SKILL.md";
    private const string Valid = "---\nname: demo\ndescription: Does things.\n---\n\nBody é\n";

    private static (string, byte[]) File(string path, string text) => (path, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Embedded_HasThePolyTermSkill()
    {
        var skill = SkillCatalog.Embedded.Skills.Should().ContainSingle().Subject;

        skill.Uri.Should().Be(PolyTermUri);
        skill.Name.Should().Be("polyterm");
        skill.Frontmatter.Keys.Should().BeEquivalentTo("name", "description");
        skill.Description.Should().Contain("Use when").And.HaveLength(skill.Description.Trim().Length);
        skill.Files[0].Uri.Should().Be(PolyTermUri);
        SkillCatalog.Embedded.Get(PolyTermUri).Should().BeSameAs(skill);
    }

    [Fact]
    public void Embedded_EveryFileCanBeRead_AndMatchesItsDigestAndSize()
    {
        foreach (var listed in SkillCatalog.Embedded.Skills.SelectMany(s => s.Files))
        {
            var served = SkillCatalog.Embedded.Read(listed.Uri);

            served.Should().NotBeNull();
            var bytes = Encoding.UTF8.GetBytes(served!.Text);
            listed.Size.Should().Be(bytes.Length);
            listed.Digest.Should().Be("sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            served.Text.Should().NotContain("\r");
        }
    }

    [Fact]
    public void Embedded_SkillStaysWithinTheRecommendedLength()
    {
        // The format's advice is under 500 lines and 5000 tokens, at roughly four characters each.
        var text = SkillCatalog.Embedded.Read(PolyTermUri)!.Text;

        text.Split('\n').Length.Should().BeLessThan(500);
        text.Length.Should().BeLessThan(20_000);
    }

    /// <summary>So that renaming or removing a tool or parameter can't leave the skill describing the old one.</summary>
    [Fact]
    public async Task Embedded_NamesOnlyToolsAndParametersTheServerHas()
    {
        var (tools, parameters) = await ToolsAndParametersAsync();
        string[] resultFields = ["has_sftp", "decided_by"];

        var text = SkillCatalog.Embedded.Read(PolyTermUri)!.Text;
        var mentioned = SnakeCaseWord().Matches(text).Select(m => m.Value).ToHashSet();
        var families = ToolFamily().Matches(text).Select(m => m.Groups[1].Value).ToHashSet();

        mentioned.Should().Contain("terminal_execute").And.BeSubsetOf([.. tools, .. parameters, .. resultFields]);
        families.Should().NotBeEmpty().And.OnlyContain(f => tools.Any(t => t.StartsWith(f, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("skill://polyterm")]
    [InlineData("skill://polyterm/")]
    [InlineData("skill://polyterm/skill.md")]
    [InlineData("skill://polyterm/../polyterm/SKILL.md")]
    [InlineData("skill://other/SKILL.md")]
    [InlineData("file:///etc/passwd")]
    [InlineData("")]
    public void UnknownUri_GivesNull(string uri)
    {
        SkillCatalog.Embedded.Get(uri).Should().BeNull();
        SkillCatalog.Embedded.Read(uri).Should().BeNull();
    }

    [Fact]
    public void Create_GivesTheSameFile_WhateverTheLineEndings()
    {
        var unix    = SkillCatalog.Create([File("demo/SKILL.md", Valid)]).Skills[0];
        var windows = SkillCatalog.Create([File(@"demo\SKILL.md", Valid.Replace("\n", "\r\n", StringComparison.Ordinal))]).Skills[0];

        windows.Files.Should().Equal(unix.Files);
        windows.Frontmatter.Should().Equal(unix.Frontmatter);
        unix.Files[0].Text.Should().Be(Valid);
        unix.Files[0].Size.Should().Be(Valid.Length + 1, "é is two bytes in UTF-8");
    }

    [Fact]
    public void Create_ListsEveryFileOfASkill_WithSkillMdFirst()
    {
        var catalog = SkillCatalog.Create([File("team/demo/A.md", "a"), File("team/demo/references/b.txt", "b"), File("team/demo/SKILL.md", Valid)]);

        var skill = catalog.Skills.Should().ContainSingle().Subject;
        skill.Files.Select(f => f.Uri).Should().Equal(
            "skill://team/demo/SKILL.md", "skill://team/demo/A.md", "skill://team/demo/references/b.txt");
        catalog.Read("skill://team/demo/references/b.txt")!.MimeType.Should().Be("text/plain");
        catalog.Get("skill://team/demo/A.md").Should().BeNull("it isn't a SKILL.md");
    }

    [Theory]
    [InlineData("Body only")]
    [InlineData("---\nname: demo\ndescription: Never closed.\n")]
    [InlineData("\uFEFF---\nname: demo\ndescription: After a byte order mark.\n---\n")]
    [InlineData("---\nname: demo\n---\n")]
    [InlineData("---\ndescription: No name.\n---\n")]
    [InlineData("---\nname: other\ndescription: Not its folder.\n---\n")]
    [InlineData("---\nname: Demo\ndescription: Capital letter.\n---\n")]
    [InlineData("---\nname: demo\nname: demo\ndescription: Twice.\n---\n")]
    [InlineData("---\nname: demo\ndescription: YAML reads this: as a map.\n---\n")]
    [InlineData("---\nname: demo\ndescription: Cut short #here\n---\n")]
    [InlineData("---\nname: demo\ndescription: \"Quoted\"\n---\n")]
    [InlineData("---\nname: demo\ndescription: Over\n  two lines\n---\n")]
    [InlineData("---\nname: demo\ndescription: Fine.\nlicense: true\n---\n")]
    [InlineData("---\nname: demo\ndescription: Fine.\nversion: 1.0\n---\n")]
    public void Create_RefusesASkillThatClientsCouldReadDifferently(string text)
    {
        var create = () => SkillCatalog.Create([File("demo/SKILL.md", text)]);

        create.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Create_RefusesFilesItCannotServe()
    {
        var binary  = () => SkillCatalog.Create([File("demo/SKILL.md", Valid), File("demo/logo.png", "x")]);
        var notUtf8 = () => SkillCatalog.Create([File("demo/SKILL.md", Valid), ("demo/a.md", [0xFF])]);
        var stray   = () => SkillCatalog.Create([File("demo/SKILL.md", Valid), File("elsewhere/a.md", "x")]);

        binary.Should().Throw<InvalidDataException>();
        notUtf8.Should().Throw<InvalidDataException>();
        stray.Should().Throw<InvalidDataException>().WithMessage("*elsewhere*");
    }

    private static async Task<(List<string> Tools, List<string> Parameters)> ToolsAndParametersAsync()
    {
        using var stdin  = new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n");
        using var stdout = new StringWriter();
        await new McpServer(new FakePolyTermClient()).RunAsync(stdin, stdout, TestContext.Current.CancellationToken);

        using var response = JsonDocument.Parse(stdout.ToString());
        var tools = response.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        return (tools.ConvertAll(t => t.GetProperty("name").GetString()!),
            [.. tools.SelectMany(t => t.GetProperty("inputSchema").GetProperty("properties").EnumerateObject()).Select(p => p.Name)]);
    }

    [GeneratedRegex(@"\b[a-z]+(?:_[a-z]+)+\b")]
    private static partial Regex SnakeCaseWord();

    [GeneratedRegex(@"\b([a-z]+_)\*")]
    private static partial Regex ToolFamily();
}
