using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;
using static PolyTerm.App.Tests.McpBridgeServiceTaskTests;

namespace PolyTerm.App.Tests;

/// <summary>Covers <c>connection_create</c> over a real named pipe (issue #196), with the user's part played by the test.</summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceCreateTests
{
    private static readonly object Suggestion = new { protocol = "ssh", name = "web1", host = "10.0.0.5" };

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _pipeName = $"pt-{Guid.NewGuid():N}"[..15]; // short, for macOS's socket path limit
        public string AuditPath { get; } = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");
        public ConnectionProfile Folder { get; } = new() { Name = "Lab", IsFolder = true, Host = "from.folder" };
        public Gate Gate { get; } = new();
        public Mock<IProfileStore> Profiles { get; } = new();
        public Mock<ISessionManager> Sessions { get; } = new();
        public McpBridgeService Service { get; }

        public Harness(int graceMs = 8000)
        {
            Profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Folder]);
            Service = new McpBridgeService(Sessions.Object, Profiles.Object, Gate, NullLogger<McpBridgeService>.Instance, _pipeName, AuditPath,
                protocols: NewConnectionDraftTests.Protocols("ssh"))
            {
                TaskGrace = TimeSpan.FromMilliseconds(graceMs),
            };
            Service.Start();
        }

        public Task<Client> ConnectAsync() => Client.ConnectAsync(_pipeName);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            File.Delete(AuditPath);
        }
    }

    [Fact]
    public async Task Saved_ReturnsWhatTheUserSaved_AndOpensNothing()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var saved = new ConnectionProfile
        {
            Name = "web one", ProtocolId = "ssh", Port = 2222, ParentId = h.Folder.Id, Inherit = InheritanceMask.Host,
            Credential = new CredentialReference("vault", "secret-item"),
        };
        h.Gate.Create = (_, _) => Task.FromResult((ApprovalDecision.ByUser(true), (ConnectionProfile?)saved));

        var response = await client.CallAsync("connection_create", Suggestion);

        var result = response.GetProperty("result");
        result.GetProperty("profile_id").GetString().Should().Be(saved.Id.ToString());
        result.GetProperty("name").GetString().Should().Be("web one");
        result.GetProperty("host").GetString().Should().Be("from.folder");
        result.GetProperty("port").GetInt32().Should().Be(2222);
        result.GetProperty("folder").GetString().Should().Be("Lab");
        result.GetProperty("approval").GetProperty("decided_by").GetString().Should().Be("user");
        response.GetRawText().Should().NotContain("secret-item").And.NotContain("vault");
        h.Sessions.Verify(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Profiles.Verify(p => p.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClosedWithoutSaving_OrDenied_IsAnError()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        (await client.CallAsync("connection_create", Suggestion)).GetProperty("error").GetString()
            .Should().Be("The user closed the New Connection dialog without saving. No connection was created.");

        h.Gate.Create = (_, _) => Task.FromResult((ApprovalDecision.ByPolicy("Deny"), (ConnectionProfile?)null));
        (await client.CallAsync("connection_create", Suggestion)).GetProperty("error").GetString()
            .Should().StartWith("Denied by MCP approval policy: the MCP approval policy is Deny");
    }

    [Fact]
    public async Task APassword_IsRefused_BeforeTheUserIsAsked_AndNotLogged()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var asked = false;
        h.Gate.Create = (_, _) => { asked = true; return Task.FromResult((ApprovalDecision.ByUser(false), (ConnectionProfile?)null)); };

        var response = await client.CallAsync("connection_create", new { protocol = "ssh", name = "web1", host = "10.0.0.5", password = "hunter2" });

        response.GetProperty("error").GetString().Should().Contain("doesn't take 'password'");
        asked.Should().BeFalse();
        await UntilAsync(() => File.Exists(h.AuditPath) && File.ReadAllText(h.AuditPath).Contains("connection_create"), "it's logged");
        File.ReadAllText(h.AuditPath).Should().Contain("host=10.0.0.5").And.Contain("refused, not logged").And.NotContain("hunter2");
    }

    [Fact]
    public async Task WhileTheUserDecides_ItIsATask_AndCancellingItClosesTheDialog()
    {
        await using var h = new Harness(graceMs: 150);
        await using var client = await h.ConnectAsync();
        var dialog = new TaskCompletionSource<(ApprovalDecision, ConnectionProfile?)>();
        var closed = false;
        h.Gate.Create = async (_, ct) =>
        {
            try { return await dialog.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { closed = true; throw; }
        };

        var response = await client.CallAsync("connection_create", Suggestion, allowTask: true);
        var task = response.GetProperty("result").GetProperty("task");
        Message(task).Should().Be("Waiting for the user to check and save the connection in PolyTerm.");
        var id = task.GetProperty("task_id").GetString()!;

        await client.CallAsync("task_cancel", new { task_id = id });

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Be("Cancelled. No connection was saved.");
        closed.Should().BeTrue();
    }

    [Fact]
    public async Task ClientLeavingBeforeAnswer_ClosesTheDialog()
    {
        await using var h = new Harness();
        var closed = new TaskCompletionSource();
        var shown = new TaskCompletionSource();
        h.Gate.Create = async (_, ct) =>
        {
            shown.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { closed.SetResult(); }
            throw new InvalidOperationException();
        };
        await using (var client = await h.ConnectAsync())
        {
            await client.SendAsync("connection_create", Suggestion);
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
