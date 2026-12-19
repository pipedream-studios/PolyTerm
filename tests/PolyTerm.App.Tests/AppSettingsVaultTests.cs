using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.Vault;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Vault settings (issue #644): each vault's values sit under its ID. The top-level properties that held them
/// before are read when that's missing and still written, because an older build drops what it doesn't know.
/// </summary>
public sealed class AppSettingsVaultTests
{
    private static AppSettings Load(string json) => JsonSerializer.Deserialize<AppSettings>(json)!;

    private static JsonElement Saved(AppSettings settings) => JsonSerializer.SerializeToElement(settings);

    [Fact]
    public void ANewInstall_HasNoVault_AndTheDefaults()
    {
        foreach (var settings in new[] { new AppSettings(), Load("{}") })
        {
            settings.VaultProvider.Should().Be("None");
            settings.Get(KeePassVault.Port).Should().Be(12546);
            settings.Get(BitwardenVault.BaseUrl).Should().Be("https://vault.bitwarden.com");
            settings.Get(BitwardenVault.LastEmail).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("KeePass", "keepass")]
    [InlineData("Bitwarden", "bitwarden")]
    [InlineData("keepass", "keepass")]
    [InlineData("None", "None")]
    [InlineData("a-newer-vault", "a-newer-vault")]
    public void TheSavedChoice_IsReadAsTheVaultsId(string saved, string expected)
    {
        Load(JsonSerializer.Serialize(new { vaultProvider = saved })).VaultProvider.Should().Be(expected);
    }

    [Fact]
    public void SettingsFromBeforeVaultsHadTheirOwn_AreReadIntoThem()
    {
        var settings = Load("""
            {"vaultProvider":"Bitwarden","keePassRpcPort":20000,"bitwardenBaseUrl":"https://vault.example.com",
             "bitwardenDeviceId":"device-1","bitwardenLastEmail":"me@example.com"}
            """);

        settings.Get(KeePassVault.Port).Should().Be(20000);
        settings.Get(BitwardenVault.BaseUrl).Should().Be("https://vault.example.com");
        settings.Get(BitwardenVault.DeviceId).Should().Be("device-1");
        settings.Get(BitwardenVault.LastEmail).Should().Be("me@example.com");

        var vaults = Saved(settings).GetProperty("vaults");
        vaults.GetProperty("keepass").GetProperty("port").GetInt32().Should().Be(20000);
        vaults.GetProperty("bitwarden").GetProperty("baseUrl").GetString().Should().Be("https://vault.example.com");
        vaults.GetProperty("bitwarden").GetProperty("deviceId").GetString().Should().Be("device-1");
        vaults.GetProperty("bitwarden").GetProperty("lastEmail").GetString().Should().Be("me@example.com");
    }

    /// <summary>Issue #495: 19455 was the default, KeePassHttp's port, so most saved files hold it.</summary>
    [Fact]
    public void ASavedOldDefaultPort_IsReadAsKeePassRpcsDefault()
    {
        Load("""{"keePassRpcPort":19455}""").Get(KeePassVault.Port).Should().Be(12546);
    }

    [Fact]
    public void APortTypedSince_IsKept_EvenTheOldDefault()
    {
        var settings = new AppSettings();
        settings.Set(KeePassVault.Port, 19455);

        Load(JsonSerializer.Serialize(settings)).Get(KeePassVault.Port).Should().Be(19455);
    }

    [Fact]
    public void Saving_WritesTheOldPropertiesToo_ForAnOlderBuild()
    {
        var settings = new AppSettings();
        settings.Set(KeePassVault.Port, 20000);
        settings.Set(BitwardenVault.BaseUrl, "https://vault.example.com");
        settings.Set(BitwardenVault.LastEmail, "me@example.com");
        var deviceId = settings.Get(BitwardenVault.DeviceId);

        var saved = Saved(settings);

        saved.GetProperty("keePassRpcPort").GetInt32().Should().Be(20000);
        saved.GetProperty("bitwardenBaseUrl").GetString().Should().Be("https://vault.example.com");
        saved.GetProperty("bitwardenLastEmail").GetString().Should().Be("me@example.com");
        saved.GetProperty("bitwardenDeviceId").GetString().Should().Be(deviceId);
    }

    [Fact]
    public void AValueUnderTheVault_WinsOverTheOldProperty()
    {
        var settings = Load("""
            {"bitwardenBaseUrl":"https://old.example.com","vaults":{"bitwarden":{"baseUrl":"https://new.example.com"}}}
            """);

        settings.Get(BitwardenVault.BaseUrl).Should().Be("https://new.example.com");
        Saved(settings).GetProperty("bitwardenBaseUrl").GetString().Should().Be("https://new.example.com");
    }

    [Fact]
    public void WhatThisBuildDoesNotKnow_IsWrittenBack()
    {
        var saved = Saved(Load("""
            {"vaultProvider":"newer","somethingNew":7,"vaults":{"newer":{"address":"here"},"keepass":{"extra":true}}}
            """));

        saved.GetProperty("vaultProvider").GetString().Should().Be("newer");
        saved.GetProperty("somethingNew").GetInt32().Should().Be(7);
        saved.GetProperty("vaults").GetProperty("newer").GetProperty("address").GetString().Should().Be("here");
        saved.GetProperty("vaults").GetProperty("keepass").GetProperty("extra").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"theme":"mine","vaults":{"keepass":{"port":"many"}}}""")]
    [InlineData("""{"theme":"mine","vaults":{"keepass":{"port":null}}}""")]
    [InlineData("""{"theme":"mine","vaults":{"keepass":null}}""")]
    [InlineData("""{"theme":"mine","vaults":null,"keePassRpcPort":null}""")]
    [InlineData("""{"theme":"mine","keePassRpcPort":"many"}""")]
    public void AnUnreadableValue_GivesTheDefault_WithoutLosingTheOtherSettings(string json)
    {
        var settings = Load(json);

        settings.Get(KeePassVault.Port).Should().Be(12546);
        settings.ThemeId.Should().Be("mine");
    }

    [Fact]
    public void TheDeviceId_IsGeneratedOnce_AndSaved()
    {
        var settings = new AppSettings();
        var deviceId = settings.Get(BitwardenVault.DeviceId);

        Guid.TryParse(deviceId, out _).Should().BeTrue();
        settings.Get(BitwardenVault.DeviceId).Should().Be(deviceId);
        Load(JsonSerializer.Serialize(settings)).Get(BitwardenVault.DeviceId).Should().Be(deviceId);
    }
}
