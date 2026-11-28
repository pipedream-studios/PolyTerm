using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class UsernameResolverTests
{
    [Theory]
    [InlineData("""{ "username": "profile" }""", "credential", "profile")]
    [InlineData("""{ "username": "profile" }""", null, "profile")]
    [InlineData("{}", "credential", "credential")]
    [InlineData("""{ "username": "" }""", "credential", "credential")]
    [InlineData("""{ "username": "  " }""", "credential", "credential")]
    [InlineData("""{ "username": null }""", "credential", "credential")]
    [InlineData("""{ "username": 42 }""", "credential", "credential")]
    [InlineData("{}", null, null)]
    [InlineData("{}", "", null)]
    [InlineData("""{ "username": "" }""", "  ", null)]
    public void Resolve_TakesTheProfilesUsername_ThenTheCredentials(string settingsJson, string? credentialUsername, string? expected)
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!;
        using var credential = new CredentialMaterial { Username = credentialUsername };

        UsernameResolver.Resolve(settings, credential).Should().Be(expected);
    }

    [Fact]
    public void Resolve_WorksWithoutACredential()
    {
        UsernameResolver.Resolve(new Dictionary<string, JsonElement>(), credential: null).Should().BeNull();
    }
}
