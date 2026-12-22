using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Which version is newer (issue #685).</summary>
public sealed class ReleaseVersionTests
{
    /// <summary>Oldest first. The pre-releases are the order SemVer gives as its example.</summary>
    private static readonly string[] Ordered =
    [
        "0.9.9", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
        "1.0.0-beta.99999999999999999999", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.0.10", "1.2.0", "1.10.0", "2.0.0",
    ];

    [Fact]
    public void Versions_AreInSemVersOrder()
    {
        for (var i = 0; i < Ordered.Length; i++)
        {
            for (var j = 0; j < Ordered.Length; j++)
            {
                ReleaseVersion.Parse(Ordered[i])!.IsNewerThan(ReleaseVersion.Parse(Ordered[j])!)
                    .Should().Be(i > j, "{0} against {1}", Ordered[i], Ordered[j]);
            }
        }
    }

    [Theory]
    [InlineData("v1.4.0", "1.4.0")]
    [InlineData("1.4.0+3691f19", "1.4.0")]
    [InlineData("v1.5.0-beta.1+build.7", "1.5.0-beta.1")]
    public void ATagOrABuildsVersion_IsRead(string text, string expected)
    {
        var version = ReleaseVersion.Parse(text);

        version!.ToString().Should().Be(expected);
        (version == ReleaseVersion.Parse(expected)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1.4")]
    [InlineData("1.4.0.1")]
    [InlineData("01.4.0")]
    [InlineData("1.4.0-")]
    [InlineData("1.4.0\n")]
    [InlineData("1.4.99999999999")]
    [InlineData("v1.4.0/../../x")]
    [InlineData("latest")]
    public void AnythingElse_IsNotAVersion(string? text)
    {
        ReleaseVersion.Parse(text).Should().BeNull();
    }
}
