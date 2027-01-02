using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>What the MCP approval prompt shows of the text an agent sent (issue #939).</summary>
public sealed class PromptTextTests
{
    [Theory]
    [InlineData("ls -la\n", "ls -la\\x0a")]
    [InlineData("a\tb\r\u0003\u007f", "a\\x09b\\x0d\\x03\\x7f")]
    [InlineData("\u009b31m", "\\x9b31m")]
    [InlineData("aЖ😀", "aЖ😀")]
    public void OnOneLine_ShowsEveryControlCharacter(string text, string shown) =>
        PromptText.OnOneLine(text).Should().Be(shown);

    [Theory]
    [InlineData("one\n\ttwo\r\nthree", "one\n\ttwo\nthree")]
    [InlineData("harmless\rrm -rf /", "harmless\\x0drm -rf /")]
    [InlineData("\u001b[8mhidden", "\\x1b[8mhidden")]
    public void Readable_KeepsLinesAndTabs_AndShowsTheRest(string text, string shown) =>
        PromptText.Readable(text).Should().Be(shown);

    [Theory]
    [InlineData("a\u202eb", "a\\u202eb")]  // turns what follows around
    [InlineData("a\u200bb", "a\\u200bb")]  // no width
    [InlineData("a\u2028b", "a\\u2028b")]  // a line break of its own
    [InlineData("a\U000e0041b", "a\\ue0041b")]  // an invisible copy of "A"
    public void CharactersThatHideOrReverseText_AreShownAsCodes(string text, string shown)
    {
        PromptText.Readable(text).Should().Be(shown);
        PromptText.OnOneLine(text).Should().Be(shown);
    }

    [Fact]
    public void ForFile_ShowsThePathTheSizeAndTheContent() =>
        PromptText.ForFile("/etc/a\nb", "port: 1\nname: é\n").Should().Be("write /etc/a\\x0ab (17 bytes)\n\nport: 1\nname: é\n");

    [Fact]
    public void ForFile_AtTheLimit_ShowsAllOfIt()
    {
        var content = new string('x', McpCallSecrets.MaxContentBytes);
        PromptText.ForFile("/a", content).Should().Be("write /a (65,536 bytes)\n\n" + content);
    }

    [Fact]
    public void ForFile_OverTheLimit_SaysHowMuchIsLeftOut_WithoutSplittingACharacter()
    {
        // The two bytes of the é are on either side of the limit.
        var start = new string('x', McpCallSecrets.MaxContentBytes - 1);
        PromptText.ForFile("/a", start + "é and the rest").Should()
            .Be("write /a (65,550 bytes: only the start is shown, 15 bytes are left out)\n\n" + start);
    }
}
