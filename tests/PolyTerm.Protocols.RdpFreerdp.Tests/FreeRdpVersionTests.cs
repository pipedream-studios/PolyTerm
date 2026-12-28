using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>Version threshold checks for the Linux system FreeRDP warning (issue #811).</summary>
public sealed class FreeRdpVersionTests
{
    [Theory]
    [InlineData(2, 11, 7, true)]
    [InlineData(3, 15, 0, true)]
    [InlineData(3, 16, 0, true)]
    [InlineData(3, 33, 0, true)]
    [InlineData(3, 33, 1, false)]
    [InlineData(3, 34, 1, false)]
    [InlineData(3, 35, 0, false)]
    [InlineData(4, 0, 0, false)]
    public void IsOlderThanRecommended_ComparesAgainst3_33_1(int major, int minor, int revision, bool expectedOld)
    {
        FreeRdpVersion.IsOlderThanRecommended(new Version(major, minor, revision)).Should().Be(expectedOld);
    }

    [Fact]
    public void IsOlderThanRecommended_NormalizesTwoAndFourPartVersions()
    {
        FreeRdpVersion.IsOlderThanRecommended(new Version(3, 33)).Should().BeTrue();
        FreeRdpVersion.IsOlderThanRecommended(new Version(3, 33, 1, 0)).Should().BeFalse();
    }
}
