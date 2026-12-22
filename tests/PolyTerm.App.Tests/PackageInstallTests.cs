using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Telling whether a package manager owns this PolyTerm (issue #686).</summary>
public sealed class PackageInstallTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("polyterm-package-").FullName;

    private string Marker => Path.Combine(_directory, "package-managed");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private PackageInstall? Detect(string? flatpakId = null, string? snap = null) =>
        PackageInstall.Detect(_directory, flatpakId, snap);

    [Fact]
    public void WithNoMarker_ItIsNotFromAPackage()
    {
        Detect().Should().BeNull();
        Detect(flatpakId: "", snap: "").Should().BeNull();
    }

    [Theory]
    [InlineData("AUR", "AUR")]
    [InlineData("  AUR \r\nanything else\n", "AUR")]
    [InlineData("", null)]
    [InlineData("\nAUR", null)]
    [InlineData("A\u0007UR", null)]
    [InlineData("A name that is much too long to be a package manager's", null)]
    public void AMarker_MakesItAPackage_WithTheNameOnItsFirstLine(string content, string? name)
    {
        File.WriteAllText(Marker, content);

        Detect().Should().Be(new PackageInstall(name));
    }

    [Fact]
    public void AMarkerThatIsNotText_StillMakesItAPackage()
    {
        File.WriteAllBytes(Marker, [0xFF, 0xC3, 0x28]);

        Detect().Should().Be(new PackageInstall((string?)null));
    }

    [Fact]
    public void AMarkerThatCannotBeRead_StillMakesItAPackage()
    {
        // A folder can't be read as a file on any platform, whoever runs the test.
        Directory.CreateDirectory(Marker);

        Detect().Should().Be(new PackageInstall((string?)null));
    }

    [Fact]
    public void Flatpak_NeedsNoMarker()
    {
        Detect(flatpakId: "studio.example.PolyTerm").Should().Be(new PackageInstall("Flatpak"));
    }

    [Fact]
    public void Snap_NeedsNoMarker_ButPolyTermHasToBeInsideTheSnap()
    {
        var parent = Path.GetDirectoryName(_directory)!;

        Detect(snap: parent).Should().Be(new PackageInstall("Snap"));
        // Started from another snap's terminal, or a folder whose name only begins the same.
        Detect(snap: Path.Combine(parent, "another-snap")).Should().BeNull();
        Detect(snap: _directory[..^1]).Should().BeNull();
    }

    [Fact]
    public void TheAdvice_NamesThePackageManager_WhenItIsKnown()
    {
        new PackageInstall("AUR").Advice.Should().Contain("(AUR)");
        new PackageInstall((string?)null).Advice.Should().NotContain("(");
    }
}
