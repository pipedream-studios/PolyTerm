using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>Covers <see cref="WebPageTitle"/>: the same page title whether the browser returns script results as JSON or as they are.</summary>
public sealed class WebPageTitleTests
{
    [Theory]
    [InlineData("My page")]
    [InlineData("\"Quoted\"")]
    [InlineData("\"")]
    [InlineData("Say \"hi\"")]
    [InlineData(@"C:\new\table \u0041")]
    [InlineData("=1+1")]
    [InlineData("null")]
    [InlineData("Zoë <b> & 日本語 🎉")]
    [InlineData("")]
    public void Decode_GivesThePagesOwnTitle_FromJsonAndFromAPlainString(string title)
    {
        WebPageTitle.Decode("=" + title).Should().Be(title);
        WebPageTitle.Decode(JsonSerializer.Serialize("=" + title)).Should().Be(title);
    }

    [Theory] // As WebView2 writes them, which is not how System.Text.Json does.
    [InlineData("\"=My page\"", "My page")]
    [InlineData("\"=\\\"Quoted\\\" \\\\ \\u003Cb> 日本語 🎉\"", "\"Quoted\" \\ <b> 日本語 🎉")]
    [InlineData("\"=\\uD83C\\uDF89\"", "🎉")]
    public void Decode_ReadsWebView2sJson(string result, string title) =>
        WebPageTitle.Decode(result).Should().Be(title);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")] // WebView2's result when the script failed.
    public void Decode_IsEmpty_WhenThereIsNoResult(string? result) =>
        WebPageTitle.Decode(result).Should().BeEmpty();

    [Theory]
    [InlineData("\"=My page")]
    [InlineData("\"=\\uD83C\"")] // Half an emoji.
    public void Decode_ThrowsJsonException_ForBrokenJson(string result)
    {
        var act = () => WebPageTitle.Decode(result);
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Script_PutsTheMarkDecodeLooksForInFrontOfTheTitle() =>
        WebPageTitle.Script.Should().Be("'=' + document.title");
}
