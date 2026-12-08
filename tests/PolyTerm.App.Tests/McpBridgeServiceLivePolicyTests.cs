using System.IO.Pipes;
using System.Text;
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
/// An action on an open session is checked against the approval policy as it stands now, not the one the session
/// opened with (issue #369). Runs the real <see cref="ApprovalGateService"/>, with a stand-in for its dialog that
/// rejects, behind a real pipe. In the <c>AppSettings</c> collection because it sets the app-wide default.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceLivePolicyTests
{
    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _globalPolicy = App.Settings.McpApprovalPolicy;
        private readonly Mock<ITerminalChannel> _terminal = new();
        private readonly Mock<IFileTransferChannel> _files = new();
        private readonly Mock<IFramebufferChannel> _framebuffer = new();
        private readonly Mock<IWebChannel> _web = new();
        private McpBridgeService _service = null!;
        private NamedPipeClientStream _pipe = null!;
        private StreamReader _reader = null!;
        private StreamWriter _writer = null!;
        private Guid _sessionId;
        private Guid _profileId;
        private int _nextId;

        public Mock<IProfileStore> Profiles { get; } = new();

        /// <summary>The connection's name in each approval dialog shown.</summary>
        public List<string> Prompts { get; } = [];

        /// <summary>The calls that reached the session's channels to change something.</summary>
        public IEnumerable<string> Actions =>
            _terminal.Invocations.Concat(_files.Invocations).Concat(_framebuffer.Invocations).Concat(_web.Invocations)
                .Select(i => i.Method.Name)
                .Where(name => !name.StartsWith("add_", StringComparison.Ordinal)
                    && !name.StartsWith("get_", StringComparison.Ordinal)
                    && name != nameof(ITerminalChannel.RegisterOutputSink));

        /// <summary>Sets what the store now holds for the session's connection.</summary>
        public void Save(string? policy, string name = "box") =>
            Profiles.Setup(p => p.GetByIdAsync(_profileId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Profile(_profileId, name, policy));

        public void Delete() =>
            Profiles.Setup(p => p.GetByIdAsync(_profileId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((ConnectionProfile?)null);

        private static ConnectionProfile Profile(Guid id, string name, string? policy)
        {
            var profile = new ConnectionProfile { Id = id, Name = name, ProtocolId = "ssh" };
            if (policy is not null)
                profile.Settings["mcpPolicy"] = JsonSerializer.SerializeToElement(policy);
            return profile;
        }

        /// <summary>Starts a bridge holding one open session, whose connection had <paramref name="policy"/> when it opened.</summary>
        public static async Task<Harness> StartAsync(string? policy, bool isSaved = true)
        {
            var ct = TestContext.Current.CancellationToken;
            var h = new Harness { _profileId = Guid.NewGuid(), _sessionId = Guid.NewGuid() };
            h.Save(policy);

            var gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance, (_, profile, _, _) =>
            {
                h.Prompts.Add(profile.Name);
                return Task.FromResult(ApprovalDecision.ByUser(false));
            });

            // Short prefix + truncated GUID - see McpBridgeServiceAttachTests.StartAsync for the macOS socket path limit.
            var pipeName = $"pt-{Guid.NewGuid():N}"[..15];
            var sessions = new Mock<ISessionManager>();
            h._service = new McpBridgeService(sessions.Object, h.Profiles.Object, gate, NullLogger<McpBridgeService>.Instance, pipeName);
            h._service.Start();
            await Task.Delay(200, ct);

            var opened = Profile(h._profileId, "box", policy);
            var session = Mock.Of<IProtocolSession>(s => s.SessionId == h._sessionId && s.Profile == opened
                && s.Terminal == h._terminal.Object && s.FileTransfer == h._files.Object
                && s.Framebuffer == h._framebuffer.Object && s.Web == h._web.Object);
            sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session, IsSaved = isSaved });

            h._pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                await h._pipe.ConnectAsync(connectCts.Token);
            h._reader = new StreamReader(h._pipe, new UTF8Encoding(false), leaveOpen: true);
            h._writer = new StreamWriter(h._pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            return h;
        }

        /// <summary>Calls a tool on the session and returns its error, or null if it succeeded.</summary>
        public async Task<string?> CallAsync(string method, Dictionary<string, object>? args = null)
        {
            var ct = TestContext.Current.CancellationToken;
            var @params = new Dictionary<string, object>(args ?? new() { ["keys"] = "x" }) { ["session_id"] = _sessionId.ToString() };
            await _writer.WriteLineAsync(JsonSerializer.Serialize(new { id = ++_nextId, method, @params }).AsMemory(), ct);
            var line = await _reader.ReadLineAsync(ct) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
        }

        /// <summary>Sends a keystroke, and returns the call's error or null.</summary>
        public Task<string?> SendKeysAsync() => CallAsync("terminal_send_keys");

        public async ValueTask DisposeAsync()
        {
            App.Settings.McpApprovalPolicy = _globalPolicy;
            _reader.Dispose();
            await _writer.DisposeAsync();
            await _pipe.DisposeAsync();
            await _service.DisposeAsync();
        }
    }

    /// <summary>Every tool that's gated on an open session.</summary>
    [Theory]
    [InlineData("terminal_execute", """{"command":"ls"}""")]
    [InlineData("terminal_send_keys", """{"keys":"x"}""")]
    [InlineData("sftp_write", """{"path":"/tmp/a","content":"x"}""")]
    [InlineData("sftp_delete", """{"path":"/tmp/a"}""")]
    [InlineData("sftp_rename", """{"source":"/tmp/a","destination":"/tmp/b"}""")]
    [InlineData("framebuffer_click", """{"x":1,"y":1}""")]
    [InlineData("framebuffer_type", """{"text":"x"}""")]
    [InlineData("framebuffer_key", """{"key":"Return"}""")]
    [InlineData("framebuffer_resize", """{"width":1024,"height":768}""")]
    [InlineData("webview_navigate", """{"url":"https://example.com/"}""")]
    [InlineData("webview_invoke_script", """{"script":"1"}""")]
    public async Task ChangingAllowToDeny_StopsTheNextAction(string method, string args)
    {
        await using var h = await Harness.StartAsync("Allow");
        h.Save("Deny");

        var error = await h.CallAsync(method, JsonSerializer.Deserialize<Dictionary<string, object>>(args));

        error.Should().Contain("policy is Deny");
        h.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangingAllowToPrompt_AsksAboutTheNextAction_UnderTheSessionsName()
    {
        await using var h = await Harness.StartAsync("Allow");
        (await h.SendKeysAsync()).Should().BeNull();
        h.Prompts.Should().BeEmpty();

        h.Save("Prompt", name: "renamed");

        (await h.SendKeysAsync()).Should().Contain("rejected it at the approval prompt");
        h.Prompts.Should().Equal("box");
        h.Actions.Should().ContainSingle("only the call made under Allow reaches the session");
    }

    [Theory]
    [InlineData("Deny")]
    [InlineData("Prompt")]
    public async Task ChangingToAllow_LetsTheNextActionRun(string openedWith)
    {
        await using var h = await Harness.StartAsync(openedWith);
        h.Save("Allow");

        (await h.SendKeysAsync()).Should().BeNull();

        h.Prompts.Should().BeEmpty();
        h.Actions.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Allow", "Deny", false)]
    [InlineData("Deny", "Allow", true)]
    public async Task ChangingToInherit_UsesTheAppWideDefault(string openedWith, string appWide, bool runs)
    {
        await using var h = await Harness.StartAsync(openedWith);
        App.Settings.McpApprovalPolicy = appWide;
        h.Save(policy: null);

        var error = await h.SendKeysAsync();

        (error is null).Should().Be(runs, error);
    }

    [Theory]
    [InlineData("Allow", "Allow", false)]
    [InlineData("Prompt", "Allow", false)]
    [InlineData(null, "Allow", false)]
    [InlineData("Allow", "Deny", false)]
    [InlineData("Deny", "Allow", true)]
    [InlineData(null, "Deny", true)]
    public async Task ADeletedConnection_StaysDeniedIfItsSessionResolvesToDeny_AndOtherwisePrompts(
        string? openedWith, string appWide, bool denied)
    {
        await using var h = await Harness.StartAsync(openedWith);
        App.Settings.McpApprovalPolicy = appWide;
        h.Delete();

        var error = await h.SendKeysAsync();

        error.Should().Contain(denied ? "policy is Deny" : "rejected it at the approval prompt");
        h.Prompts.Should().HaveCount(denied ? 0 : 1);
        h.Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "Allow", true)]
    [InlineData("Allow", "Deny", true)]
    [InlineData("Deny", "Allow", false)]
    public async Task ASessionThatWasNeverSaved_KeepsItsOwnSettings_WithoutReadingTheStore(
        string? openedWith, string appWide, bool runs)
    {
        await using var h = await Harness.StartAsync(openedWith, isSaved: false);
        App.Settings.McpApprovalPolicy = appWide;
        h.Delete();

        var error = await h.SendKeysAsync();

        (error is null).Should().Be(runs, error);
        h.Profiles.Verify(p => p.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IfTheStoreCannotBeRead_TheActionDoesNotRun()
    {
        await using var h = await Harness.StartAsync("Allow");
        h.Profiles.Setup(p => p.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("store unavailable"));

        (await h.SendKeysAsync()).Should().Contain("store unavailable");

        h.Actions.Should().BeEmpty();
    }
}
