using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class ProfileInheritanceTests
{
    [Fact]
    public void ResolveFromAncestors_ReturnsNearestValuesAndExactSourceFolders()
    {
        var rootCred = new CredentialReference("bitwarden", "root-cred");
        var root = new ConnectionProfile
        {
            Name       = "Root",
            IsFolder   = true,
            Host       = "root.example",
            Port       = 22,
            Credential = rootCred,
            Settings   = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("root-user"),
            },
        };

        var sub = new ConnectionProfile
        {
            Name       = "Sub",
            IsFolder   = true,
            ParentId   = root.Id,
            Host       = "   ", // blank -> skip and fall back to root
            Port       = 2222,
            Credential = null,
            Settings   = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("sub-user"),
            },
        };

        var byId = new Dictionary<Guid, ConnectionProfile> { [root.Id] = root, [sub.Id] = sub };
        var ancestors = ProfileInheritance.GetAncestors(sub.Id, byId);
        var inherited = ProfileInheritance.ResolveFromAncestors(ancestors);

        inherited.Host.Should().NotBeNull();
        inherited.Host!.Value.Should().Be("root.example");
        inherited.Host.Source.Should().BeSameAs(root);

        inherited.Port.Should().NotBeNull();
        inherited.Port!.Value.Should().Be(2222);
        inherited.Port.Source.Should().BeSameAs(sub);

        inherited.Credential.Should().NotBeNull();
        inherited.Credential!.Value.Should().Be(rootCred);
        inherited.Credential.Source.Should().BeSameAs(root);

        inherited.Username.Should().NotBeNull();
        inherited.Username!.Value.Should().Be("sub-user");
        inherited.Username.Source.Should().BeSameAs(sub);
    }

    [Fact]
    public void GetAncestors_StopsOnCycleAndSelfReference()
    {
        var a = new ConnectionProfile { Name = "A", IsFolder = true };
        var b = new ConnectionProfile { Name = "B", IsFolder = true, ParentId = a.Id };
        a.ParentId = b.Id;

        var byId = new Dictionary<Guid, ConnectionProfile> { [a.Id] = a, [b.Id] = b };

        ProfileInheritance.GetAncestors(a.Id, byId).Should().Equal(a, b);
        ProfileInheritance.GetAncestors(a.Id, byId, excludeId: a.Id).Should().BeEmpty();
    }

    [Fact]
    public void Resolve_ReturnsCopyWithInheritedValues_WithoutMutatingOriginal()
    {
        var folder = new ConnectionProfile
        {
            Name     = "Prod",
            IsFolder = true,
            Host     = "prod.example",
            Port     = 2222,
            Settings = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("deploy"),
            },
        };
        var child = new ConnectionProfile
        {
            Name       = "Web 1",
            ProtocolId = "ssh",
            ParentId   = folder.Id,
            Inherit    = InheritanceMask.All,
            Settings   = new Dictionary<string, JsonElement>
            {
                ["keepAliveSeconds"] = JsonSerializer.SerializeToElement(60),
            },
        };

        var byId = new Dictionary<Guid, ConnectionProfile> { [folder.Id] = folder, [child.Id] = child };
        var resolved = ProfileInheritance.Resolve(child, byId);

        resolved.Should().NotBeSameAs(child);
        resolved.Host.Should().Be("prod.example");
        resolved.Port.Should().Be(2222);
        resolved.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("deploy");
        resolved.Settings["keepAliveSeconds"].GetInt32().Should().Be(60);

        // Original profile and its Settings dictionary remain untouched.
        child.Host.Should().BeNull();
        child.Port.Should().BeNull();
        child.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
    }

    [Fact]
    public void Clone_CopiesEveryProperty_WithFreshSettingsDictionary()
    {
        var original = new ConnectionProfile
        {
            ParentId   = Guid.NewGuid(),
            IsFolder   = true,
            Name       = "Production",
            ProtocolId = "ssh",
            Host       = "prod.example",
            Port       = 2222,
            Credential = new CredentialReference("bitwarden", "item-id"),
            Settings   = new Dictionary<string, JsonElement>
            {
                [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("deploy"),
            },
            Inherit    = InheritanceMask.All,
            CreatedAt  = DateTimeOffset.UtcNow.AddDays(-5),
            UpdatedAt  = DateTimeOffset.UtcNow.AddDays(-1),
        };

        var clone = original.Clone();

        clone.Should().NotBeSameAs(original);
        clone.Id.Should().Be(original.Id);
        clone.ParentId.Should().Be(original.ParentId);
        clone.IsFolder.Should().Be(original.IsFolder);
        clone.Name.Should().Be(original.Name);
        clone.ProtocolId.Should().Be(original.ProtocolId);
        clone.Host.Should().Be(original.Host);
        clone.Port.Should().Be(original.Port);
        clone.Credential.Should().Be(original.Credential);
        clone.Inherit.Should().Be(original.Inherit);
        clone.CreatedAt.Should().Be(original.CreatedAt);
        clone.UpdatedAt.Should().Be(original.UpdatedAt);
        clone.Settings.Should().NotBeSameAs(original.Settings);
        clone.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("deploy");

        // A property added to ConnectionProfile lands here: copy it in Clone() and assert on it above.
        typeof(ConnectionProfile).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Id", "ParentId", "IsFolder", "Name", "ProtocolId", "Host", "Port", "Credential", "Settings", "Inherit", "CreatedAt", "UpdatedAt"]);
    }
}
