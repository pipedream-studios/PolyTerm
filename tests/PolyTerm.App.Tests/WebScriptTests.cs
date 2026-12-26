using System.Text.Json;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="WebScript"/>: one result format from browsers that return script results as JSON (WebView2)
/// and as plain strings (WKWebView, WebKitGTK), and a script run no more than once (issue #750). There's no
/// JavaScript here: a stub answers as a browser would.
/// </summary>
public sealed class WebScriptTests
{
    private readonly List<string> _ran = [];

    /// <summary>
    /// A page that parses only the functions containing <paramref name="parses"/>, and answers
    /// <paramref name="result"/> when the script itself runs.
    /// </summary>
    private IWebChannel Page(string? result, string parses = "", bool json = false, bool throwsOnSyntaxError = false)
    {
        var web = new Mock<IWebChannel>();
        web.Setup(w => w.InvokeScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((script, _) =>
            {
                if (script.StartsWith("'=' + typeof function", StringComparison.Ordinal))
                {
                    if (script.Contains(parses, StringComparison.Ordinal)) return Answer("=function");
                    return throwsOnSyntaxError
                        ? Task.FromException<string?>(new InvalidOperationException("browser's own error"))
                        : Task.FromResult<string?>(json ? "null" : null);
                }
                if (script == "'=ok'") return Answer("=ok");
                _ran.Add(script.ReplaceLineEndings("\n")); // the wrapper has CRLF in a Windows checkout
                return Answer(result);
            });
        return web.Object;

        Task<string?> Answer(string? s) => Task.FromResult(json && s is not null ? JsonSerializer.Serialize(s) : s);
    }

    private static Task<JsonElement> RunAsync(IWebChannel web, string script = "x") =>
        WebScript.RunAsync(web, script, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("\"My page\"")]
    [InlineData("\"\\\"Quoted\\\" C:\\\\ud83c\"")]
    [InlineData("\"null\"")]
    [InlineData("\"\"")]
    [InlineData("42.5")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("[1,\"a\",null]")]
    [InlineData("{\"a\":{\"error\":\"not one\"}}")]
    public async Task Result_IsTheSameValue_FromJsonAndPlainStringBrowsers(string value)
    {
        foreach (var json in new[] { true, false })
            (await RunAsync(Page($$"""={"result":{{value}}}""", json: json))).GetRawText().Should().Be(value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScriptThatThrew_IsAnError_WithThePagesMessage(bool json)
    {
        var act = () => RunAsync(Page("""={"error":"TypeError: x is null"}""", json: json));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The script failed: TypeError: x is null");
    }

    [Fact]
    public async Task Expression_IsReturned_WithoutItsClosingSemicolon()
    {
        await RunAsync(Page("""={"result":1}"""), "document.title; \n");

        _ran.Should().ContainSingle().Which.Should().Contain("return (\ndocument.title\n)");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Statements_RunOnceAsTheyAre_WhenTheyArentAnExpression(bool json, bool throwsOnSyntaxError)
    {
        var web = Page("""={"result":1}""", parses: "{\nvar a = 1; return a\n}", json, throwsOnSyntaxError);

        await RunAsync(web, "var a = 1; return a");

        _ran.Should().ContainSingle().Which.Should().Contain("{\nvar a = 1; return a\n}");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SyntaxError_IsAnError_AndNothingRuns(bool json, bool throwsOnSyntaxError)
    {
        var act = () => RunAsync(Page("", parses: "nothing parses", json, throwsOnSyntaxError), "1 +");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*syntax error*");
        _ran.Should().BeEmpty();
    }

    [Fact]
    public async Task PageNotReady_SaysSo_RatherThanBlamingTheScript()
    {
        // What WebChannel gives while no surface is attached.
        var act = () => RunAsync(Mock.Of<IWebChannel>(w =>
            w.InvokeScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()) == Task.FromResult<string?>(null)));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The page can't run scripts at the moment*");
    }

    [Fact]
    public async Task BrowserFailure_IsPassedOn()
    {
        var web = new Mock<IWebChannel>();
        web.Setup(w => w.InvokeScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new NotSupportedException("no browser"));

        await FluentActions.Awaiting(() => RunAsync(web.Object)).Should().ThrowAsync<NotSupportedException>().WithMessage("no browser");
    }

    [Fact]
    public async Task NoResult_IsAnError_AndTheScriptIsNotRunAgain()
    {
        await FluentActions.Awaiting(() => RunAsync(Page(null))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*may have run*");

        _ran.Should().ContainSingle();
    }

    [Fact]
    public async Task HalfAnEmoji_BecomesAReplacementCharacter()
    {
        var result = await RunAsync(Page("""={"result":"a\ud83c \\ud83c 🎉"}"""));

        result.GetString().Should().Be("a\uFFFD \\ud83c 🎉");
    }

    [Fact]
    public async Task ResultNestedTooDeeply_IsAnError()
    {
        var value = new string('[', 62) + new string(']', 62);

        await FluentActions.Awaiting(() => RunAsync(Page($$"""={"result":{{value}}}""")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*nested too deeply*");
    }
}
