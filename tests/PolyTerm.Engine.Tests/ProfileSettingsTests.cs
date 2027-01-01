using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class ProfileSettingsTests
{
    private static readonly Dictionary<string, JsonElement> s_settings =
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{ "text": " a ", "empty": "", "number": 5, "on": true, "off": false, "nothing": null }""")!;

    [Theory]
    [InlineData("text", " a ")]
    [InlineData("empty", "")]
    [InlineData("number", null)]
    [InlineData("nothing", null)]
    [InlineData("missing", null)]
    public void GetString(string key, string? expected) => s_settings.GetString(key).Should().Be(expected);

    [Theory]
    [InlineData("number", 5)]
    [InlineData("text", null)]
    [InlineData("missing", null)]
    public void GetInt(string key, int? expected) => s_settings.GetInt(key).Should().Be(expected);

    [Theory]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData("text", false)]
    [InlineData("missing", false)]
    public void IsOn(string key, bool expected) => s_settings.IsOn(key).Should().Be(expected);

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{ "shareClipboard": true }""", true)]
    [InlineData("""{ "shareClipboard": null }""", true)]
    [InlineData("""{ "shareClipboard": false }""", false)]
    public void SharesClipboard(string settings, bool expected) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settings)!.SharesClipboard().Should().Be(expected);
}
