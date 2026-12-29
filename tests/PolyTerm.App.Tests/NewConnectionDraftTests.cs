using System.Text.Json;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers what an agent may suggest with <c>connection_create</c> (issue #196).</summary>
public sealed class NewConnectionDraftTests
{
    private static readonly ConnectionProfile Production = Folder("Production");
    private static readonly ConnectionProfile Web = Folder("Web", Production.Id);
    private static readonly ConnectionProfile Test = Folder("Test");
    private static readonly ConnectionProfile TestWeb = Folder("Web", Test.Id);

    private static ConnectionProfile Folder(string name, Guid? parent = null) => new() { Name = name, IsFolder = true, ParentId = parent };

    internal static IProtocolRegistry Protocols(params string[] ids)
    {
        var all = ids.Select(id =>
        {
            var protocol = new Mock<IProtocolDescriptor>();
            string? reason = id == "rdp" ? "no FreeRDP" : null;
            protocol.SetupGet(p => p.Id).Returns(id);
            protocol.SetupGet(p => p.DisplayName).Returns(id.ToUpperInvariant());
            protocol.SetupGet(p => p.DefaultPort).Returns(id == "ssh" ? 22 : 0);
            protocol.Setup(p => p.IsAvailable(out reason)).Returns(reason is null);
            return protocol.Object;
        }).ToList();
        var registry = new Mock<IProtocolRegistry>();
        registry.SetupGet(r => r.All).Returns(all);
        return registry.Object;
    }

    private static NewConnectionDraft Read(string json) =>
        NewConnectionDraft.Read(JsonDocument.Parse(json).RootElement, [Production, Web, Test, TestWeb],
            Protocols("ssh", "rdp", "vnc", "serial", "https", "telnet", "local-shell"));

    [Fact]
    public void ReadsEveryField()
    {
        var draft = Read("""{"protocol":"SSH","name":" web1 ","host":"10.0.0.5","port":2222,"username":"root","folder":"production / web","private_key_path":"~/.ssh/id_ed25519"}""");

        var key = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh/id_ed25519");
        draft.Should().Be(new NewConnectionDraft("ssh", "web1", "10.0.0.5", 2222, "root", Web.Id, "Production / Web", key));
        draft.Summary.Should().Be($"protocol, name, host, port, username, folder (Production / Web), private key file ({key})");
    }

    [Fact]
    public void OnlyProtocolNameAndHostAreNeeded() =>
        Read("""{"protocol":"ssh","name":"a","host":"b","port":null,"username":""}""").Should().Be(new NewConnectionDraft("ssh", "a", "b"));

    [Theory]
    [InlineData("password")]
    [InlineData("credential")]
    [InlineData("mcpPolicy")]
    [InlineData("tunnels")]
    [InlineData("jumpHostProfileId")]
    [InlineData("driveShares")]
    [InlineData("Host")]
    public void AnythingElse_IsRefused_WithoutRepeatingItsValue(string parameter)
    {
        var read = () => Read($$"""{"protocol":"ssh","name":"a","host":"b","{{parameter}}":"hunter2"}""");

        read.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain($"'{parameter}'").And.NotContain("hunter2");
    }

    [Theory]
    [InlineData("""{"name":"a","host":"b"}""", "requires 'protocol'")]
    [InlineData("""{"protocol":"ssh","host":"b"}""", "requires 'name'")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"  "}""", "requires 'host'")]
    [InlineData("""{"protocol":"gopher","name":"a","host":"b"}""", "Unknown protocol 'gopher'")]
    [InlineData("""{"protocol":"local-shell","name":"a","host":"b"}""", "Unknown protocol")]
    [InlineData("""{"protocol":"rdp","name":"a","host":"b"}""", "no FreeRDP")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","port":0}""", "1 to 65535")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","port":70000}""", "1 to 65535")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","port":"x"}""", "1 to 65535")]
    [InlineData("""{"protocol":"ssh","name":"a","host":5}""", "'host' has to be text")]
    [InlineData("""{"protocol":"ssh","name":"a\nb","host":"b"}""", "line breaks or invisible")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b\u202Ec"}""", "line breaks or invisible")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","private_key_path":"keys/id"}""", "absolute path")]
    [InlineData("""{"protocol":"telnet","name":"a","host":"b","private_key_path":"/id"}""", "Only an SSH")]
    [InlineData("""{"protocol":"vnc","name":"a","host":"b","username":"x"}""", "no 'username'")]
    [InlineData("""{"protocol":"https","name":"a","host":"b","username":"x"}""", "no 'username'")]
    [InlineData("""{"protocol":"serial","name":"a","host":"COM3","port":1}""", "no 'port'")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","folder":"Nope"}""", "\"Production / Web\"")]
    [InlineData("""{"protocol":"ssh","name":"a","host":"b","folder":"Web"}""", "matches several folders")]
    public void WrongValues_AreRefused(string json, string expected) =>
        FluentActions.Invoking(() => Read(json)).Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(expected);

    [Fact]
    public void PortAsText_AndFolderByItsNameAlone_AreTaken()
    {
        var draft = Read("""{"protocol":"ssh","name":"a","host":"b","port":"2222","folder":"test"}""");

        draft.Port.Should().Be(2222);
        draft.FolderId.Should().Be(Test.Id);
    }
}
