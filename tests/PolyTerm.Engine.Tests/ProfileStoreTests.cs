using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Engine.Storage;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ProfileStore _store;

    public ProfileStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-{Guid.NewGuid()}.db");
        _store  = new ProfileStore(_dbPath, NullLogger<ProfileStore>.Instance);
    }

    [Fact]
    public async Task SaveAndRetrieve_RoundTrips()
    {
        var profile = new ConnectionProfile
        {
            Name       = "Test SSH",
            ProtocolId = "ssh",
            Host       = "192.168.1.1",
            Port       = 22,
        };

        await _store.SaveAsync(profile, TestContext.Current.CancellationToken);
        var retrieved = await _store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);

        retrieved.Should().NotBeNull();
        retrieved!.Name.Should().Be("Test SSH");
        retrieved.Host.Should().Be("192.168.1.1");
        retrieved.Port.Should().Be(22);
    }

    [Fact]
    public async Task Delete_RemovesProfile()
    {
        var profile = new ConnectionProfile { Name = "To Delete", ProtocolId = "ssh" };
        await _store.SaveAsync(profile, TestContext.Current.CancellationToken);
        await _store.DeleteAsync(profile.Id, TestContext.Current.CancellationToken);

        var retrieved = await _store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);
        retrieved.Should().BeNull();
    }

    [Fact]
    public async Task GetChildren_ReturnsFolderContents()
    {
        var folder = new ConnectionProfile { Name = "Folder", ProtocolId = "", IsFolder = true };
        await _store.SaveAsync(folder, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile { Name = "Child SSH", ProtocolId = "ssh", ParentId = folder.Id };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var children = await _store.GetChildrenAsync(folder.Id, TestContext.Current.CancellationToken);
        children.Should().ContainSingle(p => p.Id == child.Id);
    }

    [Fact]
    public async Task Update_ChangesName()
    {
        var profile = new ConnectionProfile { Name = "Original", ProtocolId = "ssh" };
        await _store.SaveAsync(profile, TestContext.Current.CancellationToken);

        profile.Name = "Updated";
        await _store.SaveAsync(profile, TestContext.Current.CancellationToken);

        var retrieved = await _store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);
        retrieved!.Name.Should().Be("Updated");
    }

    [Fact]
    public async Task ResolveAsync_InheritsHostFromParent_WhenOwnHostIsNull()
    {
        var parent = new ConnectionProfile { Name = "Parent", ProtocolId = "", IsFolder = true, Host = "parent-host" };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Host = null, Inherit = InheritanceMask.Host,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().Be("parent-host");
    }

    [Fact]
    public async Task ResolveAsync_DoesNotInherit_WhenInheritFlagNotSet()
    {
        var parent = new ConnectionProfile { Name = "Parent", ProtocolId = "", IsFolder = true, Host = "parent-host" };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Host = null, Inherit = InheritanceMask.None,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_DoesNotOverwrite_OwnNonNullHost()
    {
        var parent = new ConnectionProfile { Name = "Parent", ProtocolId = "", IsFolder = true, Host = "parent-host" };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Host = "own-host", Inherit = InheritanceMask.Host,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().Be("own-host");
    }

    [Fact]
    public async Task ResolveAsync_NearestAncestor_WinsOverOuterAncestor()
    {
        var farCredential  = new CredentialReference("bitwarden", "far-item");
        var nearCredential = new CredentialReference("bitwarden", "near-item");

        var grandparent = new ConnectionProfile
        {
            Name       = "Grandparent",
            ProtocolId = "",
            IsFolder   = true,
            Host       = "far-host",
            Port       = 2200,
            Credential = farCredential,
            Settings   = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("far-user"),
            },
        };
        await _store.SaveAsync(grandparent, TestContext.Current.CancellationToken);

        var parent = new ConnectionProfile
        {
            Name       = "Parent",
            ProtocolId = "",
            IsFolder   = true,
            ParentId   = grandparent.Id,
            Host       = "near-host",
            Port       = null, // unset on immediate parent -> falls back to grandparent
            Credential = nearCredential,
            Settings   = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("near-user"),
            },
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name       = "Child",
            ProtocolId = "ssh",
            ParentId   = parent.Id,
            Host       = null,
            Port       = null,
            Credential = null,
            Inherit    = InheritanceMask.All,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().Be("near-host");
        resolved.Port.Should().Be(2200);
        resolved.Credential.Should().Be(nearCredential);
        resolved.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("near-user");
    }

    [Fact]
    public async Task ResolveAsync_InheritsHost_WhenOwnHostIsBlank_AndSkipsBlankIntermediateFolder()
    {
        var grandparent = new ConnectionProfile
        {
            Name = "Grandparent", ProtocolId = "", IsFolder = true, Host = "gp-host",
        };
        await _store.SaveAsync(grandparent, TestContext.Current.CancellationToken);

        var parent = new ConnectionProfile
        {
            Name = "Parent", ProtocolId = "", IsFolder = true, ParentId = grandparent.Id, Host = "   ",
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Host = "", Inherit = InheritanceMask.Host,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().Be("gp-host");
    }

    [Fact]
    public async Task ResolveAsync_InheritsPortAndCredential_WhenFlagsSet()
    {
        var credential = new CredentialReference("os-keychain", "some-item-ref");
        var parent = new ConnectionProfile
        {
            Name = "Parent", ProtocolId = "", IsFolder = true, Port = 2222, Credential = credential,
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Port = null, Credential = null, Inherit = InheritanceMask.Port | InheritanceMask.Credential,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Port.Should().Be(2222);
        resolved.Credential.Should().Be(credential);
    }

    [Fact]
    public async Task ResolveAsync_InheritsUsername_WhenSettingsFlagSet_AndPreservesOwnSettings()
    {
        var parent = new ConnectionProfile
        {
            Name = "Parent", ProtocolId = "", IsFolder = true,
            Settings = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("ops"),
            },
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Settings = new Dictionary<string, JsonElement>
            {
                ["keepAliveSeconds"] = JsonSerializer.SerializeToElement(30),
            },
            Inherit = InheritanceMask.Settings,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("ops");
        resolved.Settings["keepAliveSeconds"].GetInt32().Should().Be(30);
    }

    [Fact]
    public async Task ResolveAsync_DoesNotOverwriteOwnUsername_AndFillsBlankUsername()
    {
        var parent = new ConnectionProfile
        {
            Name = "Parent", ProtocolId = "", IsFolder = true,
            Settings = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("folder-user"),
            },
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var withOwn = new ConnectionProfile
        {
            Name = "WithOwn", ProtocolId = "ssh", ParentId = parent.Id,
            Settings = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("own-user"),
            },
            Inherit = InheritanceMask.Settings,
        };
        var withBlank = new ConnectionProfile
        {
            Name = "WithBlank", ProtocolId = "ssh", ParentId = parent.Id,
            Settings = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("  "),
            },
            Inherit = InheritanceMask.Settings,
        };
        var withoutFlag = new ConnectionProfile
        {
            Name = "WithoutFlag", ProtocolId = "ssh", ParentId = parent.Id,
            Inherit = InheritanceMask.None,
        };
        await _store.SaveAsync(withOwn, TestContext.Current.CancellationToken);
        await _store.SaveAsync(withBlank, TestContext.Current.CancellationToken);
        await _store.SaveAsync(withoutFlag, TestContext.Current.CancellationToken);

        var resolvedOwn     = await _store.ResolveAsync(withOwn.Id, TestContext.Current.CancellationToken);
        var resolvedBlank   = await _store.ResolveAsync(withBlank.Id, TestContext.Current.CancellationToken);
        var resolvedNoFlag  = await _store.ResolveAsync(withoutFlag.Id, TestContext.Current.CancellationToken);

        resolvedOwn.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("own-user");
        resolvedBlank.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("folder-user");
        resolvedNoFlag.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
    }

    /// <summary>
    /// By design in v1: <see cref="InheritanceMask.Settings"/> only inherits <c>"username"</c>;
    /// other settings such as <c>"mcpPolicy"</c> stay local to the profile so approval-gate policy
    /// does not unexpectedly cascade from folders.
    /// </summary>
    [Fact]
    public async Task ResolveAsync_DoesNotInheritNonInheritableSettingsKeys()
    {
        var parent = new ConnectionProfile
        {
            Name = "Parent", ProtocolId = "", IsFolder = true,
            Settings = new Dictionary<string, JsonElement>
            {
                ["mcpPolicy"] = JsonSerializer.SerializeToElement("Allow"),
            },
        };
        await _store.SaveAsync(parent, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = parent.Id,
            Inherit = InheritanceMask.Settings,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Settings.Should().NotContainKey("mcpPolicy");
    }

    [Fact]
    public async Task ResolveAsync_HandlesParentCycle_WithoutLooping()
    {
        var folderA = new ConnectionProfile { Name = "A", ProtocolId = "", IsFolder = true, Host = "host-a" };
        var folderB = new ConnectionProfile { Name = "B", ProtocolId = "", IsFolder = true, ParentId = folderA.Id, Port = 2222 };
        folderA.ParentId = folderB.Id;

        await _store.SaveAsync(folderA, TestContext.Current.CancellationToken);
        await _store.SaveAsync(folderB, TestContext.Current.CancellationToken);

        var child = new ConnectionProfile
        {
            Name = "Child", ProtocolId = "ssh", ParentId = folderA.Id,
            Inherit = InheritanceMask.Host | InheritanceMask.Port,
        };
        await _store.SaveAsync(child, TestContext.Current.CancellationToken);

        var resolved = await _store.ResolveAsync(child.Id, TestContext.Current.CancellationToken);

        resolved.Host.Should().Be("host-a");
        resolved.Port.Should().Be(2222);
    }

    public void Dispose()
    {
        (_store as IAsyncDisposable)?.DisposeAsync().AsTask().Wait();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }
}
