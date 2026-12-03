using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The KeePass port setting (issue #495): it defaulted to 19455, KeePassHttp's port, and settings are saved whole,
/// so most saved files hold it. KeePassRPC listens on 12546.
/// </summary>
public sealed class AppSettingsKeePassPortTests
{
    [Fact]
    public void ANewInstall_UsesKeePassRpcsDefaultPort()
    {
        new AppSettings().KeePassRpcPort.Should().Be(12546);
        JsonSerializer.Deserialize<AppSettings>("{}")!.KeePassRpcPort.Should().Be(12546);
    }

    [Fact]
    public void ASavedOldDefault_IsReadAsKeePassRpcsDefaultPort()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"vaultProvider":"KeePass","keePassRpcPort":19455}""")!;

        settings.KeePassRpcPort.Should().Be(12546);
        settings.VaultProvider.Should().Be("KeePass");
    }

    [Fact]
    public void AnyOtherSavedPort_IsKept()
    {
        JsonSerializer.Deserialize<AppSettings>("""{"keePassRpcPort":20000}""")!.KeePassRpcPort.Should().Be(20000);
    }

    [Fact]
    public void ThePortIsOnlyChangedOnLoad_NotWhenSet()
    {
        var settings = new AppSettings { KeePassRpcPort = 19455 };

        settings.KeePassRpcPort.Should().Be(19455, "a port typed in Vault Provider is kept for this run");
    }
}
