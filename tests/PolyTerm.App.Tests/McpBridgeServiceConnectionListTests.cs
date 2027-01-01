using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="McpBridge.Tools.McpConnectionTools.ConnectionListAsync"/> folder-inheritance resolution (issue #591):
/// connections that inherit <see cref="ConnectionProfile.Host"/> from ancestor folders report their
/// resolved host rather than <c>null</c>, while folders are excluded and store objects are not mutated.
/// </summary>
public sealed class McpBridgeServiceConnectionListTests
{
    private static McpBridgeService MakeService(params ConnectionProfile[] profiles)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profiles);
        return new McpBridgeService(
            Mock.Of<ISessionManager>(),
            store.Object,
            Mock.Of<IApprovalGate>(),
            NullLogger<McpBridgeService>.Instance);
    }

    private static List<JsonElement> ParseConnections(object result)
    {
        var json = JsonSerializer.SerializeToElement(result);
        return json.GetProperty("connections").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task ConnectionListAsync_ResolvesInheritedHost_NearestFolderWins()
    {
        var root = new ConnectionProfile { Name = "Root", IsFolder = true, Host = "root.example" };
        var sub = new ConnectionProfile { Name = "Sub", IsFolder = true, ParentId = root.Id, Host = "sub.example" };
        var blankSub = new ConnectionProfile { Name = "BlankSub", IsFolder = true, ParentId = root.Id, Host = "   " };

        var underSub = new ConnectionProfile
        {
            Name = "web-sub",
            ProtocolId = "ssh",
            ParentId = sub.Id,
            Inherit = InheritanceMask.Host,
        };
        var underBlankSub = new ConnectionProfile
        {
            Name = "web-root-fallback",
            ProtocolId = "ssh",
            ParentId = blankSub.Id,
            Inherit = InheritanceMask.Host,
        };

        var service = MakeService(root, sub, blankSub, underSub, underBlankSub);

        var connections = ParseConnections(await service.Connections.ConnectionListAsync(TestContext.Current.CancellationToken));

        connections.Should().HaveCount(2);
        connections.Single(c => c.GetProperty("name").GetString() == "web-sub")
            .GetProperty("host").GetString().Should().Be("sub.example");
        connections.Single(c => c.GetProperty("name").GetString() == "web-root-fallback")
            .GetProperty("host").GetString().Should().Be("root.example");

        connections.Single(c => c.GetProperty("name").GetString() == "web-sub")
            .GetProperty("folder").GetString().Should().Be("Root / Sub");

        // Store profiles must not be mutated in place.
        underSub.Host.Should().BeNull();
        underBlankSub.Host.Should().BeNull();
    }

    [Fact]
    public async Task ConnectionListAsync_RespectsOwnHostAndInheritanceFlag()
    {
        var folder = new ConnectionProfile { Name = "Prod", IsFolder = true, Host = "folder.example" };
        var emptyFolder = new ConnectionProfile { Name = "Empty", IsFolder = true };

        var withOwnHost = new ConnectionProfile
        {
            Name = "own-host",
            ProtocolId = "ssh",
            ParentId = folder.Id,
            Host = "own.example",
            Inherit = InheritanceMask.Host,
        };
        var withoutFlag = new ConnectionProfile
        {
            Name = "no-inherit",
            ProtocolId = "ssh",
            ParentId = folder.Id,
            Inherit = InheritanceMask.None,
        };
        var atTheRoot = new ConnectionProfile { Name = "at-the-root", ProtocolId = "ssh", Host = "root.example" };
        var missingAncestorHost = new ConnectionProfile
        {
            Name = "missing-host",
            ProtocolId = "ssh",
            ParentId = emptyFolder.Id,
            Inherit = InheritanceMask.Host,
        };

        var service = MakeService(folder, emptyFolder, withOwnHost, withoutFlag, missingAncestorHost, atTheRoot);

        var connections = ParseConnections(await service.Connections.ConnectionListAsync(TestContext.Current.CancellationToken));

        connections.Should().HaveCount(4);
        connections.Single(c => c.GetProperty("name").GetString() == "at-the-root")
            .GetProperty("folder").ValueKind.Should().Be(JsonValueKind.Null);
        connections.Single(c => c.GetProperty("name").GetString() == "own-host")
            .GetProperty("host").GetString().Should().Be("own.example");
        connections.Single(c => c.GetProperty("name").GetString() == "no-inherit")
            .GetProperty("host").ValueKind.Should().Be(JsonValueKind.Null);
        connections.Single(c => c.GetProperty("name").GetString() == "missing-host")
            .GetProperty("host").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
