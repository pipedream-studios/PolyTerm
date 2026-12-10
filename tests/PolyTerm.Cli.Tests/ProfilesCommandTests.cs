using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PolyTerm.Cli.Commands;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Cli.Tests;

/// <summary>Covers the <c>profiles list/add/delete</c> subcommands — no connect-failure surface here (no session is ever opened), just <see cref="IProfileStore"/> CRUD.</summary>
[Collection("ConsoleRedirect")]
public sealed class ProfilesCommandTests
{
    private static IServiceProvider MakeServices(IProfileStore store) =>
        new ServiceCollection().AddSingleton(store).BuildServiceProvider();

    [Fact]
    public async Task List_PrintsEverySavedProfile()
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ConnectionProfile { Name = "prod-web", ProtocolId = "ssh", Host = "10.0.0.1", Port = 22 },
            new ConnectionProfile { Name = "db-box", ProtocolId = "ssh", Host = "10.0.0.2", Port = 2222 },
        ]);

        var command = ProfilesCommand.Build(MakeServices(store.Object));

        var (exitCode, output, _) = await ConsoleCapture.RunAsync(command, "list");

        exitCode.Should().Be(0);
        output.Should().Contain("prod-web").And.Contain("10.0.0.1:22");
        output.Should().Contain("db-box").And.Contain("10.0.0.2:2222");
    }

    [Fact]
    public async Task List_ResolvesInheritedHostAndPort_NearestFolderWins()
    {
        var root = new ConnectionProfile { Name = "Root", IsFolder = true, Host = "root.example", Port = 22 };
        var sub = new ConnectionProfile { Name = "Sub", IsFolder = true, ParentId = root.Id, Port = 2222 };
        var inherited = new ConnectionProfile
        {
            Name       = "inherited-box",
            ProtocolId = "ssh",
            ParentId   = sub.Id,
            Inherit    = InheritanceMask.Host | InheritanceMask.Port,
        };
        var ownHostInheritedPort = new ConnectionProfile
        {
            Name       = "override-host",
            ProtocolId = "ssh",
            ParentId   = sub.Id,
            Host       = "10.0.0.5",
            Inherit    = InheritanceMask.Port,
        };
        var noInherit = new ConnectionProfile
        {
            Name       = "plain-local",
            ProtocolId = "local-shell",
            ParentId   = sub.Id,
            Inherit    = InheritanceMask.None,
        };

        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [root, sub, inherited, ownHostInheritedPort, noInherit]);

        var command = ProfilesCommand.Build(MakeServices(store.Object));

        var (exitCode, output, _) = await ConsoleCapture.RunAsync(command, "list");

        exitCode.Should().Be(0);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Single(l => l.Contains("inherited-box", StringComparison.Ordinal))
            .Should().Contain("root.example:2222");
        lines.Single(l => l.Contains("override-host", StringComparison.Ordinal))
            .Should().Contain("10.0.0.5:2222");
        lines.Single(l => l.Contains("plain-local", StringComparison.Ordinal))
            .Should().NotContain("root.example").And.NotContain("2222").And.EndWith("plain-local");
    }

    [Fact]
    public async Task List_FormatsFoldersAndPartialEndpointsCleanly()
    {
        var folderWithDefaults = new ConnectionProfile { Name = "Prod", IsFolder = true, Host = "10.0.0.1", Port = 2222 };
        var emptyFolder = new ConnectionProfile { Name = "Empty", IsFolder = true };
        var hostOnly = new ConnectionProfile { Name = "web", ProtocolId = "ssh", Host = "10.0.0.9" };
        var portOnly = new ConnectionProfile { Name = "port-only", ProtocolId = "ssh", Port = 2200 };

        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [folderWithDefaults, emptyFolder, hostOnly, portOnly]);

        var command = ProfilesCommand.Build(MakeServices(store.Object));

        var (exitCode, output, _) = await ConsoleCapture.RunAsync(command, "list");

        exitCode.Should().Be(0);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Single(l => l.Contains("Prod", StringComparison.Ordinal))
            .Should().Contain("folder").And.EndWith("10.0.0.1:2222");
        lines.Single(l => l.Contains("Empty", StringComparison.Ordinal))
            .Should().Contain("folder").And.EndWith("Empty");
        lines.Single(l => l.Contains("web", StringComparison.Ordinal))
            .Should().EndWith("10.0.0.9");
        lines.Single(l => l.Contains("port-only", StringComparison.Ordinal))
            .Should().EndWith(":2200");
    }

    [Fact]
    public async Task Add_SavesAProfile_WithTheGivenFields()
    {
        var store = new Mock<IProfileStore>();
        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<ConnectionProfile, CancellationToken>((p, _) =>
            {
                saved = p;
                return Task.FromResult(p);
            });

        var command = ProfilesCommand.Build(MakeServices(store.Object));

        var (exitCode, output, _) = await ConsoleCapture.RunAsync(command,
            "add", "--name", "new-box", "--protocol", "ssh", "--host", "10.0.0.5", "--port", "22", "--username", "alice");

        exitCode.Should().Be(0);
        saved.Should().NotBeNull();
        saved!.Name.Should().Be("new-box");
        saved.ProtocolId.Should().Be("ssh");
        saved.Host.Should().Be("10.0.0.5");
        saved.Port.Should().Be(22);
        saved.Settings["username"].GetString().Should().Be("alice");
        output.Should().Contain("Created profile");
    }

    [Fact]
    public async Task Delete_RemovesTheGivenProfile()
    {
        var store = new Mock<IProfileStore>();
        var id = Guid.NewGuid();
        store.Setup(s => s.DeleteAsync(id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var command = ProfilesCommand.Build(MakeServices(store.Object));

        var (exitCode, output, _) = await ConsoleCapture.RunAsync(command, "delete", id.ToString());

        exitCode.Should().Be(0);
        store.Verify(s => s.DeleteAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        output.Should().Contain("Deleted");
    }
}
