using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Reading the highlights out of a release's notes (issue #687).</summary>
public sealed class ReleaseHighlightsTests
{
    /// <summary>Each block as one line, so a test reads as what comes out.</summary>
    private static string[] Read(string notes) => ReleaseHighlights.Parse(notes).Select(Describe).ToArray();

    private static string Describe(NoteBlock block) => block.Kind switch
    {
        NoteBlockKind.Heading => "# ",
        NoteBlockKind.Bullet => new string(' ', 2 * block.Depth) + "- ",
        NoteBlockKind.CodeLine => "| ",
        _ => "",
    } + string.Concat(block.Runs.Select(Describe));

    private static string Describe(NoteRun run)
    {
        var text = run.Code ? $"<code>{run.Text}</code>" : run.Text;
        if (run.Bold) text = $"<b>{text}</b>";
        return run.Link is { } link ? $"<a {link.AbsoluteUri}>{text}</a>" : text;
    }

    private static string ReadText(string text) => string.Join("\n", Read("## Highlights\n" + text));

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void NotesAsTheyAreWritten_AreRead(string newLine)
    {
        var notes = """
            Intro.

            ## Highlights in v1.5.0

            ### Vaults
            - **KeePassXC:** a new vault, see `docs/keepassxc.md`.
              - Inner
            - Thanks to the [reporter](https://github.com/pipedream-studios/PolyTerm/issues/1)

            Closing words
            over two lines.

            ## What's Changed
            * Something by @someone
            """.ReplaceLineEndings(newLine);

        Read(notes).Should().Equal(
            "# Vaults",
            "- <b>KeePassXC:</b> a new vault, see <code>docs/keepassxc.md</code>.",
            "  - Inner",
            "- Thanks to the <a https://github.com/pipedream-studios/PolyTerm/issues/1>reporter</a>",
            "Closing words over two lines.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Just some text.")]
    [InlineData("## What's Changed\n* A change")]
    [InlineData("### Highlights\n- Not a section of its own")]
    [InlineData("##Highlights\n- Not a heading")]
    [InlineData("## Highlights in v1.5.0\n\n## What's Changed\n* A change")]
    [InlineData("```\n## Highlights\n- An example\n```")]
    public void WithoutHighlights_ThereIsNothing(string notes) => Read(notes).Should().BeEmpty();

    [Theory]
    [InlineData("## highlights\n- One", "- One")]
    [InlineData("# Highlights\n- One\n# Next\n- Two", "- One")]
    [InlineData("## Highlights ##\n- One", "- One")]
    [InlineData("## Highlights\n- One\n## Highlights again\n- Two", "- One")]
    public void TheSection_RunsToTheNextHeadingAsBig(string notes, string expected) => Read(notes).Should().Equal(expected);

    [Theory]
    [InlineData("**never closed", "**never closed")]
    [InlineData("a ` tick", "a ` tick")]
    [InlineData("****", "****")]
    [InlineData("[no address]", "[no address]")]
    [InlineData("[open](https://example.com", "[open](https://example.com")]
    [InlineData("[]()", "[]()")]
    [InlineData("| a | table |", "| a | table |")]
    [InlineData("1. numbered", "1. numbered")]
    [InlineData("<b>HTML</b> & more", "<b>HTML</b> & more")]
    [InlineData("snake_case and 2 * 3 * 4", "snake_case and 2 * 3 * 4")]
    [InlineData(@"\*\*not bold\*\*", "**not bold**")]
    [InlineData(@"C:\Users\", @"C:\Users\")]
    [InlineData("`**not bold**`", "<code>**not bold**</code>")]
    [InlineData("**bold with `code`**", "<b>bold with </b><b><code>code</code></b>")]
    [InlineData("**[bold](https://example.com/)**", "<a https://example.com/><b>bold</b></a>")]
    [InlineData("![A picture](https://example.com/a.png)", "A picture")]
    [InlineData("[wiki](https://example.com/a_(b))", "<a https://example.com/a_(b)>wiki</a>")]
    [InlineData("[titled](https://example.com/ \"Title\")", "<a https://example.com/>titled</a>")]
    [InlineData("<!-- hidden -->\nshown", "shown")]
    [InlineData("<!-- hidden\nstill hidden -->\nshown", "shown")]
    [InlineData("bell\a and escape\u001b[31m", "bell and escape[31m")]
    public void OtherMarkdown_IsShownSensibly(string text, string expected) => ReadText(text).Should().Be(expected);

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ssh://example.com/")]
    [InlineData("docs/themes.md")]
    [InlineData("//example.com/")]
    [InlineData("https://github.com@example.com/")]
    public void OnlyHttpsLinks_CanBeOpened(string address) => ReadText($"[words]({address})").Should().Be("words");

    [Fact]
    public void CodeBlocks_KeepTheirSpaces() =>
        Read("## Highlights\n```bash\nif x\n  ## y\n```\nafter").Should().Equal(
            "| <code>if x</code>", "| <code>  ## y</code>", "after");

    [Fact]
    public void NotesThatAreFarTooLong_AreCutShort()
    {
        var lines = Enumerable.Repeat("- " + new string('[', 5000), 5000);

        var blocks = ReleaseHighlights.Parse("## Highlights\n" + string.Join('\n', lines));

        blocks.Should().HaveCount(ReleaseHighlights.MaxBlocks);
        blocks[0].Text.Length.Should().BeLessThanOrEqualTo(ReleaseHighlights.MaxLineLength);
        blocks[0].Text.Should().EndWith("…");
    }
}
