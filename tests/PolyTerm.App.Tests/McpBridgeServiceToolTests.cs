using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// What every tool has in common, one tool at a time: what it asks the user, does and answers, the order it checks things
/// in, and what stops it once it has started. Calls are given to the bridge as it would have read them from its pipe.
/// </summary>
public sealed class McpBridgeServiceToolTests
{
    private const string Approval = """{"policy":"Allow","decided_by":"policy"}""";
    private const string NoDesktop = "Session has no graphical desktop (framebuffer or native host).";

    /// <summary>Keeps what reaches a session's channels. Like a real channel, it does nothing once its token is cancelled.</summary>
    private sealed class Recorder
    {
        public List<string> Actions { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        /// <summary>Runs while an action is under way.</summary>
        public Action? During { get; set; }

        public void Act(string action, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Actions.Add(action);
            Tokens.Add(ct);
            During?.Invoke();
            ct.ThrowIfCancellationRequested();
        }

        public ValueTask SendPointer(PointerEvent e, CancellationToken ct)
        {
            Act($"{e.Kind} {e.Button} {e.X},{e.Y}", ct);
            return ValueTask.CompletedTask;
        }

        public ValueTask SendKey(KeyEvent e, CancellationToken ct)
        {
            Act($"{e.Kind} {e.KeySymbol}", ct);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BridgeLog(ListLogger log) : ILogger<McpBridgeService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            log.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly McpBridgeService _service;
        private readonly string _auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");

        public Mock<ISessionManager> Sessions { get; } = new();
        public Mock<IProfileStore> Profiles { get; } = new();
        public Mock<IApprovalGate> Gate { get; } = new();
        public Recorder Recorder { get; } = new();
        public ListLogger Log { get; } = new();
        public CancellationTokenSource Call { get; } = new();
        public CancellationTokenSource Shutdown { get; } = new();

        /// <summary>What the user was asked to approve.</summary>
        public List<string> Asked { get; } = [];

        /// <summary>Runs while the user is being asked, with the token that closes the question.</summary>
        public Action<CancellationToken>? WhileAsked { get; set; }

        public byte[] Download { get; set; } = "hello"u8.ToArray();
        public byte[]? WebPicture { get; set; } = [1, 2, 3];

        public Harness(bool withProtocols = true)
        {
            Gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((McpAction action, ConnectionProfile _, string detail, CancellationToken ct) =>
                {
                    Asked.Add($"{action}: {detail}");
                    WhileAsked?.Invoke(ct);
                    return ApprovalDecision.ByPolicy("Allow");
                });
            Sessions.Setup(s => s.CloseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns(async (Guid _, CancellationToken ct) =>
                {
                    await Task.Yield();
                    Recorder.Act("close", ct);
                });
            _service = new McpBridgeService(Sessions.Object, Profiles.Object, Gate.Object, new BridgeLog(Log), TestPipe.NewName(), _auditPath,
                protocols: withProtocols ? NewConnectionDraftTests.Protocols("ssh") : null);
        }

        /// <summary>Opens a session with every kind of channel, or none. Its desktop is a framebuffer or a native window.</summary>
        public FakeSession Open(bool channels = true, bool native = false)
        {
            var session = new FakeSession
            {
                Profile      = new() { Name = "box", ProtocolId = "ssh" },
                Terminal     = channels ? Terminal() : null,
                FileTransfer = channels ? Files() : null,
                Web          = channels ? Web() : null,
                Framebuffer  = channels && !native ? Framebuffer() : null,
                NativeHost   = channels && native ? NativeHost() : null,
            };
            Sessions.Raise(s => s.SessionOpened += null, Sessions.Object, new SessionEventArgs { Session = session });
            return session;
        }

        private ITerminalChannel Terminal()
        {
            var terminal = new Mock<ITerminalChannel>();
            terminal.Setup(t => t.SendInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> data, CancellationToken ct) =>
                {
                    Recorder.Act($"input {Encoding.UTF8.GetString(data.Span)}", ct);
                    return ValueTask.CompletedTask;
                });
            return terminal.Object;
        }

        private IFileTransferChannel Files()
        {
            var files = new Mock<IFileTransferChannel>();
            files.Setup(f => f.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken ct) =>
                {
                    Recorder.Act($"list {path}", ct);
                    return
                    [
                        new RemoteFileInfo { Name = "a.txt", FullPath = "/a.txt", IsDirectory = false, Size = 5, LastModified = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) },
                    ];
                });
            files.Setup(f => f.DownloadAsync(It.IsAny<string>(), It.IsAny<Stream>(), null, It.IsAny<CancellationToken>()))
                .Returns(async (string path, Stream local, IProgress<TransferProgress>? _, CancellationToken ct) =>
                {
                    Recorder.Act($"download {path}", ct);
                    await local.WriteAsync(Download, ct);
                });
            files.Setup(f => f.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
                .Returns(async (Stream local, string path, IProgress<TransferProgress>? _, CancellationToken ct) =>
                {
                    using var reader = new StreamReader(local, leaveOpen: true);
                    Recorder.Act($"upload {path} {await reader.ReadToEndAsync(ct)}", ct);
                });
            files.Setup(f => f.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string path, CancellationToken ct) =>
                {
                    await Task.Yield();
                    Recorder.Act($"delete {path}", ct);
                });
            files.Setup(f => f.RenameAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string from, string to, CancellationToken ct) =>
                {
                    await Task.Yield();
                    Recorder.Act($"rename {from} {to}", ct);
                });
            return files.Object;
        }

        private IWebChannel Web()
        {
            var web = new Mock<IWebChannel>();
            web.SetupGet(w => w.CurrentUri).Returns(new Uri("https://example.com"));
            web.Setup(w => w.NavigateAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Returns(async (Uri uri, CancellationToken ct) =>
                {
                    await Task.Yield();
                    Recorder.Act($"navigate {uri}", ct);
                });
            web.Setup(w => w.CaptureScreenshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((CancellationToken ct) =>
                {
                    Recorder.Act("capture", ct);
                    return WebPicture;
                });
            web.Setup(w => w.InvokeScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string script, CancellationToken ct) =>
                {
                    var asksIfItParses = script.StartsWith("'=' + typeof", StringComparison.Ordinal);
                    Recorder.Act(asksIfItParses ? "parse" : "run", ct);
                    return asksIfItParses ? "=function" : """={"result":42}""";
                });
            return web.Object;
        }

        private IFramebufferChannel Framebuffer()
        {
            var desktop = new Mock<IFramebufferChannel>();
            desktop.SetupGet(d => d.Format).Returns(FramebufferFormat.Rgba32);
            desktop.SetupGet(d => d.Width).Returns(2);
            desktop.SetupGet(d => d.Height).Returns(1);
            desktop.Setup(d => d.CaptureSnapshot()).Returns(new byte[8]);
            desktop.Setup(d => d.SendPointerAsync(It.IsAny<PointerEvent>(), It.IsAny<CancellationToken>())).Returns(Recorder.SendPointer);
            desktop.Setup(d => d.SendKeyAsync(It.IsAny<KeyEvent>(), It.IsAny<CancellationToken>())).Returns(Recorder.SendKey);
            desktop.Setup(d => d.ResizeAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int width, int height, CancellationToken ct) =>
                {
                    Recorder.Act($"resize {width}x{height}", ct);
                    return ValueTask.FromResult(FramebufferResizeResult.RequestSent);
                });
            return desktop.Object;
        }

        private INativeHostChannel NativeHost()
        {
            var desktop = new Mock<INativeHostChannel>();
            desktop.Setup(d => d.CaptureSnapshot()).Returns((new byte[8], 2, 1));
            desktop.Setup(d => d.SendPointerAsync(It.IsAny<PointerEvent>(), It.IsAny<CancellationToken>())).Returns(Recorder.SendPointer);
            desktop.Setup(d => d.SendKeyAsync(It.IsAny<KeyEvent>(), It.IsAny<CancellationToken>())).Returns(Recorder.SendKey);
            desktop.Setup(d => d.ResizeAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int width, int height, CancellationToken ct) =>
                {
                    Recorder.Act($"resize {width}x{height}", ct);
                    return ValueTask.CompletedTask;
                });
            return desktop.Object;
        }

        /// <summary>The whole response: an ID, with a result or an error. <paramref name="args"/> is JSON, and gets the session's ID.</summary>
        public async Task<JsonElement> CallAsync(string method, string args = "{}", string? sessionId = null)
        {
            var @params = JsonNode.Parse(args)!.AsObject();
            if (sessionId is not null) @params["session_id"] = sessionId;
            var call = _service.ReadCall(new JsonObject { ["id"] = 1, ["method"] = method, ["params"] = @params }.ToJsonString());
            var response = await _service.RunCallAsync(call, turn: null, CancellationToken.None, Shutdown.Token, Call.Token);
            using var doc = JsonDocument.Parse(response);
            return doc.RootElement.Clone();
        }

        public Task<JsonElement> CallAsync(string method, string args, FakeSession session) =>
            CallAsync(method, args, session.SessionId.ToString());

        public IEnumerable<JsonElement> Audit => File.ReadAllLines(_auditPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line));

        public async ValueTask DisposeAsync()
        {
            await _service.DisposeAsync();
            Call.Dispose();
            Shutdown.Dispose();
            File.Delete(_auditPath);
        }
    }

    private static string? Error(JsonElement response) =>
        response.TryGetProperty("error", out var error) ? error.GetString() : null;

    /// <summary>Tool, whether the desktop is a native window, arguments, what the user is asked, what reaches the session, the result.</summary>
    public static TheoryData<string, bool, string, string?, string[], string> Answers => new()
    {
        { "session_list", false, "{}", null, [], """{"sessions":[{"id":"{id}","name":"box","protocol":"ssh","state":"Connected","has_sftp":true}]}""" },
        { "connection_close", false, "{}", null, ["close"], """{"ok":true}""" },

        { "terminal_send_keys", false, """{"keys":"ls\u0003"}""", @"TerminalSendKeys: ls\x03", ["input ls\u0003"], $$"""{"ok":true,"approval":{{Approval}}}""" },

        { "attach_send_input", false, """{"data":"ls\r"}""", null, ["input ls\r"], """{"ok":true}""" },
        { "attach_stop", false, "{}", null, [], """{"ok":true}""" },
        { "attach_framebuffer_send_pointer", false, """{"x":1,"y":2,"button":"none","kind":"move"}""", null, ["Move None 1,2"], """{"ok":true}""" },
        { "attach_framebuffer_send_pointer", true, """{"x":1,"y":2,"kind":"release"}""", null, ["Release Left 1,2"], """{"ok":true}""" },
        { "attach_framebuffer_send_key", false, """{"keysym":"65","kind":"release"}""", null, ["Release 65"], """{"ok":true}""" },
        { "attach_framebuffer_send_key", true, """{"keysym":"Return","kind":"press"}""", null, ["Press Return"], """{"ok":true}""" },
        { "attach_framebuffer_resize", false, """{"width":800,"height":600}""", null, ["resize 800x600"], """{"ok":true,"sent":true,"width":800,"height":600}""" },
        { "attach_framebuffer_resize", true, """{"width":800,"height":600}""", null, ["resize 800x600"], """{"ok":true,"sent":true,"width":800,"height":600}""" },

        { "sftp_list", false, "{}", null, ["list /"], """{"path":"/","entries":[{"name":"a.txt","path":"/a.txt","is_dir":false,"size":5,"modified":"2026-01-02T03:04:05.0000000\u002B00:00"}]}""" },
        { "sftp_read", false, """{"path":"/a.txt"}""", null, ["download /a.txt"], """{"path":"/a.txt","text":"hello","size":5}""" },
        { "sftp_write", false, """{"path":"/b","content":"hé"}""", "SftpWrite: write /b", ["upload /b hé"], $$"""{"path":"/b","bytes_written":3,"approval":{{Approval}}}""" },
        { "sftp_delete", false, """{"path":"/b"}""", "SftpDelete: delete /b", ["delete /b"], $$"""{"ok":true,"path":"/b","approval":{{Approval}}}""" },
        { "sftp_rename", false, """{"source":"/b","destination":"/c"}""", "SftpRename: rename /b -> /c", ["rename /b /c"], $$"""{"ok":true,"source":"/b","destination":"/c","approval":{{Approval}}}""" },

        { "framebuffer_click", false, """{"x":5,"y":7}""", "FramebufferClick: click (left) at (5, 7)", ["Press Left 5,7", "Release Left 5,7"], $$"""{"ok":true,"approval":{{Approval}}}""" },
        { "framebuffer_click", true, """{"x":5,"y":7,"button":"middle"}""", "FramebufferClick: click (middle) at (5, 7)", ["Press Middle 5,7", "Release Middle 5,7"], $$"""{"ok":true,"approval":{{Approval}}}""" },
        // Beyond Latin-1 a framebuffer gets 0x01000000 + the code point. A native window gets the character itself, without a release.
        { "framebuffer_type", false, """{"text":"aЖ"}""", "FramebufferType: type 2 character(s)", ["Press 97", "Release 97", "Press 16778262", "Release 16778262"], $$"""{"ok":true,"chars_sent":2,"approval":{{Approval}}}""" },
        { "framebuffer_type", true, """{"text":"aЖ"}""", "FramebufferType: type 2 character(s)", ["Press a", "Press Ж"], $$"""{"ok":true,"chars_sent":2,"approval":{{Approval}}}""" },
        { "framebuffer_key", false, """{"key":"Return"}""", "FramebufferKey: press Return", ["Press Return", "Release Return"], $$"""{"ok":true,"approval":{{Approval}}}""" },
        { "framebuffer_key", true, """{"key":"Return"}""", "FramebufferKey: press Return", ["Press Return", "Release Return"], $$"""{"ok":true,"approval":{{Approval}}}""" },
        { "framebuffer_resize", true, """{"width":800,"height":600}""", "FramebufferResize: resize to 800x600", ["resize 800x600"], $$"""{"ok":true,"sent":true,"width":800,"height":600,"approval":{{Approval}}}""" },

        { "webview_navigate", false, """{"url":"https://example.org/x"}""", "WebNavigate: navigate to https://example.org/x", ["navigate https://example.org/x"], $$"""{"ok":true,"approval":{{Approval}}}""" },
        { "webview_get_url", false, "{}", null, [], """{"url":"https://example.com/"}""" },
        { "webview_screenshot", false, "{}", null, ["capture"], """{"image_base64":"AQID"}""" },
        { "webview_invoke_script", false, """{"script":"6*7"}""", "WebInvokeScript: run script: 6*7", ["parse", "run"], $$"""{"result":42,"approval":{{Approval}}}""" },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task ATool_AsksActsAndAnswers(string method, bool native, string args, string? asked, string[] actions, string result)
    {
        await using var h = new Harness();
        var session = h.Open(native: native);

        var response = await h.CallAsync(method, args, session);

        Error(response).Should().BeNull();
        response.GetProperty("result").GetRawText().Should().Be(result.Replace("{id}", session.SessionId.ToString()));
        h.Asked.Should().Equal(asked is null ? [] : [asked]);
        h.Recorder.Actions.Should().Equal(actions);
        var end = h.Audit.Should().HaveCount(2).And.Subject.Last();
        end.GetProperty("success").GetBoolean().Should().BeTrue();
        end.GetProperty("approval").GetRawText().Should().Be(asked is null ? "null" : """{"allowed":true,"policy":"Allow","decided_by":"policy"}""");
    }

    [Fact]
    public async Task ADeniedCall_IsInTheAuditLog_WithTheDecision()
    {
        await using var h = new Harness();
        h.Gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Deny"));

        await h.CallAsync("terminal_send_keys", """{"keys":"ls"}""", h.Open());

        var end = h.Audit.Last();
        end.GetProperty("success").GetBoolean().Should().BeFalse();
        end.GetProperty("error").GetString().Should().Contain("the MCP approval policy is Deny");
        end.GetProperty("approval").GetRawText().Should().Be("""{"allowed":false,"policy":"Deny","decided_by":"policy"}""");
    }

    /// <summary>A value that isn't in the call as given is there in another form, which would be logged (issue #831).</summary>
    [Theory]
    [InlineData("terminal_execute", """{"command":"login 'ab'\\''cd99'","secrets":["ab'cd99"]}""", "isn't in this call exactly as given")]
    [InlineData("terminal_execute", """{"command":"rm -rf /data","secrets":["rm -rf /data"]}""", "The whole command can't be marked")]
    [InlineData("framebuffer_type", """{"text":"hunter2","secrets":[7]}""", "has to be a list of strings")]
    public async Task ACallWithSecretsMarkedWrongly_IsRefused_BeforeAnyoneIsAsked(string method, string args, string error)
    {
        await using var h = new Harness();

        var response = await h.CallAsync(method, args, h.Open());

        Error(response).Should().Contain(error);
        h.Asked.Should().BeEmpty();
        h.Recorder.Actions.Should().BeEmpty();
        h.Audit.First().GetProperty("detail").GetString().Should().Contain("not logged").And.NotContainAny("cd99", "hunter2", "rm -rf");
        h.Audit.Last().GetProperty("error").GetString().Should().Contain(error);
    }

    [Fact]
    public async Task AMarkedSecret_IsSent_ButNotLogged_NorInTheError()
    {
        await using var h = new Harness();
        h.Recorder.During = () => throw new IOException("refused: made-up-1");

        var response = await h.CallAsync("terminal_send_keys", """{"keys":"login jo made-up-1\r","secrets":["made-up-1"]}""", h.Open());

        h.Recorder.Actions.Should().Equal("input login jo made-up-1\r");
        Error(response).Should().Be("refused: made-up-1", "the agent gave it, and may need it to understand the error");
        h.Audit.First().GetProperty("detail").GetString().Should().Contain("login jo <hidden: marked by agent>");
        h.Audit.Last().GetProperty("error").GetString().Should().Be("refused: <hidden: marked by agent>");
    }

    // AvaloniaTheory: the picture is encoded on the UI thread. It's empty, because the headless renderer writes none.
    [AvaloniaTheory]
    [InlineData("framebuffer_screenshot", false)]
    [InlineData("framebuffer_screenshot", true)]
    [InlineData("attach_start", true)]
    [InlineData("attach_framebuffer_read", true)]
    public async Task APictureOfTheDesktop_HasItsSizeFormatAndVersion(string method, bool native)
    {
        await using var h = new Harness();
        var session = h.Open(native: native);
        session.Terminal = null;

        var response = await h.CallAsync(method, "{}", session);

        response.GetProperty("result").GetRawText().Should()
            .Be($$"""{"kind":"framebuffer","image_base64":"","width":2,"height":1,"format":"{{(native ? "Bgra32" : "Rgba32")}}","version":1}""");
        h.Asked.Should().BeEmpty();
    }

    /// <summary>
    /// Tool, whether the desktop is a native window, arguments, whether cancelling the call stops what it has started,
    /// and everything that reaches the session if the call is cancelled during the first of it.
    /// </summary>
    public static TheoryData<string, bool, string, bool, string[]> Started => new()
    {
        { "connection_close", false, "{}", false, ["close"] },
        { "terminal_send_keys", false, """{"keys":"a"}""", true, ["input a"] },

        // A person's own input. Nothing cancels one of these calls but the app closing.
        { "attach_send_input", false, """{"data":"a"}""", false, ["input a"] },
        { "attach_framebuffer_send_pointer", false, """{"x":1,"y":2,"kind":"press"}""", false, ["Press Left 1,2"] },
        { "attach_framebuffer_send_key", false, """{"keysym":"65","kind":"press"}""", false, ["Press 65"] },
        { "attach_framebuffer_resize", false, """{"width":800,"height":600}""", false, ["resize 800x600"] },

        // Reading can stop, but a change to the server's files is finished.
        { "sftp_list", false, "{}", true, ["list /"] },
        { "sftp_read", false, """{"path":"/a"}""", true, ["download /a"] },
        { "sftp_write", false, """{"path":"/a","content":"b"}""", false, ["upload /a b"] },
        { "sftp_delete", false, """{"path":"/a"}""", false, ["delete /a"] },
        { "sftp_rename", false, """{"source":"/a","destination":"/b"}""", false, ["rename /a /b"] },

        // What has been pressed is released.
        { "framebuffer_click", false, """{"x":1,"y":2}""", false, ["Press Left 1,2", "Release Left 1,2"] },
        { "framebuffer_click", true, """{"x":1,"y":2}""", false, ["Press Left 1,2", "Release Left 1,2"] },
        { "framebuffer_key", false, """{"key":"Return"}""", false, ["Press Return", "Release Return"] },
        { "framebuffer_type", false, """{"text":"ab"}""", false, ["Press 97", "Release 97"] },
        { "framebuffer_type", true, """{"text":"ab"}""", false, ["Press a"] },
        { "framebuffer_resize", false, """{"width":800,"height":600}""", false, ["resize 800x600"] },

        { "webview_navigate", false, """{"url":"https://example.org/"}""", true, ["navigate https://example.org/"] },
        { "webview_screenshot", false, "{}", true, ["capture"] },
        { "webview_invoke_script", false, """{"script":"1"}""", true, ["parse"] },
    };

    [Theory]
    [MemberData(nameof(Started))]
    public async Task CancellingACall_ThatHasStarted_StopsOnlyWhatCanStopHalfway(string method, bool native, string args, bool stops, string[] actions)
    {
        await using var h = new Harness();
        var session = h.Open(native: native);
        h.Recorder.During = h.Call.Cancel;

        var response = await h.CallAsync(method, args, session);

        h.Recorder.Actions.Should().Equal(actions);
        h.Recorder.Tokens.Should().AllSatisfy(t => t.IsCancellationRequested.Should().Be(stops));
        // Typing stops too, but only between characters.
        Error(response).Should().Be(stops || method == "framebuffer_type" ? "Request cancelled." : null);
    }

    [Theory]
    [MemberData(nameof(Started))]
    public async Task ClosingTheApp_StopsACall_WhateverItIsDoing(string method, bool native, string args, bool stops, string[] actions)
    {
        _ = stops;
        await using var h = new Harness();
        var session = h.Open(native: native);
        h.Recorder.During = h.Shutdown.Cancel;

        var response = await h.CallAsync(method, args, session);

        h.Recorder.Actions.Should().Equal(actions[0]);
        Error(response).Should().Be("The operation was canceled.");
    }

    [Theory]
    [InlineData("terminal_execute", """{"command":"ls"}""")]
    [InlineData("terminal_send_keys", """{"keys":"a"}""")]
    [InlineData("sftp_write", """{"path":"/a","content":"b"}""")]
    [InlineData("sftp_delete", """{"path":"/a"}""")]
    [InlineData("sftp_rename", """{"source":"/a","destination":"/b"}""")]
    [InlineData("framebuffer_click", """{"x":1,"y":2}""")]
    [InlineData("framebuffer_type", """{"text":"ab"}""")]
    [InlineData("framebuffer_key", """{"key":"Return"}""")]
    [InlineData("framebuffer_resize", """{"width":800,"height":600}""")]
    [InlineData("webview_navigate", """{"url":"https://example.org/"}""")]
    [InlineData("webview_invoke_script", """{"script":"1"}""")]
    public async Task CancellingACall_WhileTheUserIsAsked_ClosesTheQuestion_AndEvenAYesDoesNothing(string method, string args)
    {
        await using var h = new Harness();
        var session = h.Open();
        var closed = false;
        h.WhileAsked = ct =>
        {
            h.Call.Cancel();
            closed = ct.IsCancellationRequested;
        };

        var response = await h.CallAsync(method, args, session);

        closed.Should().BeTrue();
        h.Recorder.Actions.Should().BeEmpty();
        Error(response).Should().Be("Request cancelled.");
    }

    [Fact]
    public async Task CancellingAConnectionList_StopsReadingTheStore()
    {
        await using var h = new Harness();
        h.Profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync((CancellationToken ct) =>
        {
            h.Call.Cancel();
            ct.ThrowIfCancellationRequested();
            return [];
        });

        Error(await h.CallAsync("connection_list")).Should().Be("Request cancelled.");
    }

    [Fact]
    public async Task CancellingAConnectionCreate_AfterTheUserHasSaved_StillAnswers()
    {
        await using var h = new Harness();
        var saved = new ConnectionProfile { Name = "web", ProtocolId = "ssh" };
        h.Profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync((CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return [];
        });
        h.Gate.Setup(g => g.AskForConnectionAsync(It.IsAny<NewConnectionDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                h.Call.Cancel();
                return (ApprovalDecision.ByUser(true), saved);
            });

        var response = await h.CallAsync("connection_create", """{"protocol":"ssh","name":"web","host":"web.test"}""");

        response.GetProperty("result").GetProperty("profile_id").GetString().Should().Be(saved.Id.ToString());
    }

    [Fact]
    public async Task AConnectionCreate_WithoutProtocols_IsNotAvailable()
    {
        await using var h = new Harness(withProtocols: false);

        Error(await h.CallAsync("connection_create")).Should().Be("connection_create isn't available.");
    }

    [Fact]
    public async Task IfTheSessionOfACancelledOpen_CannotBeClosed_TheLogAndTheAuditLogSaySo()
    {
        await using var h = new Harness();
        var profile = new ConnectionProfile { Name = "web", ProtocolId = "ssh" };
        h.Profiles.Setup(p => p.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        h.Sessions.Setup(s => s.OpenAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            h.Call.Cancel();
            return new FakeSession { Profile = profile };
        });
        h.Recorder.During = () => throw new InvalidOperationException("It won't close.");

        var response = await h.CallAsync("connection_open", $$"""{"profile_id":"{{profile.Id}}"}""");

        Error(response).Should().Be("Request cancelled.");
        h.Recorder.Actions.Should().Equal("close");
        h.Log.Warnings.Should().Equal("MCP bridge: couldn't close the session of a cancelled connection_open");
        h.Audit.Where(e => e.GetProperty("event").GetString() == "start")
            .Select(e => (e.GetProperty("tool").GetString(), e.GetProperty("detail").GetString()))
            .Should().Equal(("connection_open", $"{{profile_id={profile.Id}}}"), ("connection_close", "{to cancel connection_open}"));
        var ends = h.Audit.Where(e => e.GetProperty("event").GetString() == "end").ToList();
        ends.Select(e => (e.GetProperty("tool").GetString(), e.GetProperty("error").GetString()))
            .Should().Equal(("connection_close", "It won't close."), ("connection_open", "Cancelled by client."));
        ends[1].GetProperty("profile").GetString().Should().Be("web");
        ends[1].GetProperty("session_id").GetString().Should().Be(ends[0].GetProperty("session_id").GetString(), "it says which session it opened");
    }

    /// <summary>A missing argument is noticed before the session is looked for, and a missing session before anything else.</summary>
    [Theory]
    [InlineData("terminal_read", "{}")]
    [InlineData("terminal_execute", """{"command":"ls"}""")]
    [InlineData("terminal_send_keys", """{"keys":"a"}""")]
    [InlineData("attach_start", "{}")]
    [InlineData("attach_read", """{"since":0}""")]
    [InlineData("attach_send_input", """{"data":"a"}""")]
    [InlineData("attach_framebuffer_read", "{}")]
    [InlineData("attach_framebuffer_send_pointer", """{"x":1,"y":2,"kind":"no such kind"}""")]
    [InlineData("attach_framebuffer_send_key", """{"keysym":"65","kind":"no such kind"}""")]
    [InlineData("attach_framebuffer_resize", """{"width":0,"height":0}""")]
    [InlineData("sftp_list", "{}")]
    [InlineData("sftp_read", """{"path":"/a"}""")]
    [InlineData("sftp_write", """{"path":"/a","content":"b"}""")]
    [InlineData("sftp_delete", """{"path":"/a"}""")]
    [InlineData("sftp_rename", """{"source":"/a","destination":"/b"}""")]
    [InlineData("framebuffer_screenshot", "{}")]
    [InlineData("framebuffer_click", """{"x":1,"y":2,"button":"no such button"}""")]
    [InlineData("framebuffer_type", """{"text":"ab"}""")]
    [InlineData("framebuffer_key", """{"key":"Return"}""")]
    [InlineData("framebuffer_resize", """{"width":0,"height":0}""")]
    [InlineData("webview_navigate", """{"url":"not a url"}""")]
    [InlineData("webview_get_url", "{}")]
    [InlineData("webview_screenshot", "{}")]
    [InlineData("webview_invoke_script", """{"script":"1"}""")]
    public async Task Arguments_AreCheckedFirst_ThenTheSession(string method, string args)
    {
        await using var h = new Harness();
        h.Open();
        var unknown = Guid.NewGuid().ToString();

        Error(await h.CallAsync(method)).Should().Be("Missing required parameter 'session_id' (alias: 'id').");
        Error(await h.CallAsync(method, args, unknown))
            .Should().Be($"Session '{unknown}' not found. Use session_list to get current session IDs.");

        foreach (var name in JsonNode.Parse(args)!.AsObject().Select(p => p.Key).Where(name => name != "button"))
        {
            var without = JsonNode.Parse(args)!.AsObject();
            without.Remove(name);
            Error(await h.CallAsync(method, without.ToJsonString(), unknown))
                .Should().Be("The given key was not present in the dictionary.", $"'{name}' is missing");
        }
        h.Asked.Should().BeEmpty();
    }

    /// <summary>For a remote desktop it comes after the approval, as what the session has is only looked at when the input is sent.</summary>
    [Theory]
    [InlineData("terminal_execute", """{"command":"ls"}""", "Session has no terminal.", false)]
    [InlineData("terminal_send_keys", """{"keys":"a"}""", "Session has no terminal.", false)]
    [InlineData("attach_send_input", """{"data":"a"}""", "Session has no terminal.", false)]
    [InlineData("attach_framebuffer_read", "{}", NoDesktop, false)]
    [InlineData("attach_framebuffer_send_pointer", """{"x":1,"y":2,"kind":"press"}""", NoDesktop, false)]
    [InlineData("attach_framebuffer_send_key", """{"keysym":"65","kind":"press"}""", NoDesktop, false)]
    [InlineData("attach_framebuffer_resize", """{"width":800,"height":600}""", NoDesktop, false)]
    [InlineData("sftp_list", "{}", "Session has no SFTP channel.", false)]
    [InlineData("sftp_read", """{"path":"/a"}""", "Session has no SFTP channel.", false)]
    [InlineData("sftp_write", """{"path":"/a","content":"b"}""", "Session has no SFTP channel.", false)]
    [InlineData("sftp_delete", """{"path":"/a"}""", "Session has no SFTP channel.", false)]
    [InlineData("sftp_rename", """{"source":"/a","destination":"/b"}""", "Session has no SFTP channel.", false)]
    [InlineData("framebuffer_click", """{"x":1,"y":2}""", NoDesktop, true)]
    [InlineData("framebuffer_type", """{"text":"ab"}""", NoDesktop, true)]
    [InlineData("framebuffer_key", """{"key":"Return"}""", NoDesktop, true)]
    [InlineData("framebuffer_resize", """{"width":800,"height":600}""", NoDesktop, true)]
    [InlineData("webview_navigate", """{"url":"not a url"}""", "Session has no embedded web view.", false)]
    [InlineData("webview_screenshot", "{}", "Session has no embedded web view.", false)]
    [InlineData("webview_invoke_script", """{"script":"1"}""", "Session has no embedded web view.", false)]
    public async Task ASessionWithoutWhatTheToolNeeds_IsAnError(string method, string args, string error, bool asks)
    {
        await using var h = new Harness();
        var session = h.Open(channels: false);

        Error(await h.CallAsync(method, args, session)).Should().Be(error);

        h.Asked.Should().HaveCount(asks ? 1 : 0);
    }

    [Theory]
    [InlineData("terminal_execute", """{"command":"ls","shell":"tcsh"}""", "Unknown shell 'tcsh'. Use auto, posix, fish, powershell, cmd or none.", true)]
    [InlineData("attach_framebuffer_send_pointer", """{"x":1,"y":2,"kind":"hover","button":"wheel"}""", "Unknown button 'wheel' — expected left, right, middle, or none.", false)]
    [InlineData("attach_framebuffer_send_pointer", """{"x":1,"y":2,"kind":"hover"}""", "Unknown pointer event kind 'hover' — expected press, release, or move.", false)]
    [InlineData("attach_framebuffer_send_key", """{"keysym":"65","kind":"move"}""", "Unknown key event kind 'move' — expected press or release.", false)]
    [InlineData("framebuffer_click", """{"x":1,"y":2,"button":"none"}""", "Unknown button 'none' — expected left, right, or middle.", true)]
    public async Task AnArgumentTheToolDoesNotKnow_IsAnError_AndNothingIsSent(string method, string args, string error, bool asks)
    {
        await using var h = new Harness();
        var session = h.Open();

        Error(await h.CallAsync(method, args, session)).Should().Be(error);

        h.Asked.Should().HaveCount(asks ? 1 : 0);
        h.Recorder.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task SftpRead_TakesOnlySmallTextFiles()
    {
        await using var h = new Harness();
        var session = h.Open();

        h.Download = new byte[200_001];
        Error(await h.CallAsync("sftp_read", """{"path":"/a"}""", session))
            .Should().StartWith("File is ").And.EndWith("bytes — too large for sftp_read (max 200 KB). Download it instead.");

        h.Download = [0xFF, 0xFE];
        Error(await h.CallAsync("sftp_read", """{"path":"/a"}""", session))
            .Should().Be("'/a' contains non-UTF-8 bytes — it is likely a binary file.");
    }

    [Fact]
    public async Task WebScreenshot_SaysSo_IfThereIsNone()
    {
        await using var h = new Harness { WebPicture = null };

        Error(await h.CallAsync("webview_screenshot", "{}", h.Open())).Should().Be("Screenshot capture isn't available for this session.");
    }

    /// <summary>Otherwise the channel would think that the button or key is still held once it has reconnected (issue #900).</summary>
    [Fact]
    public async Task WhileReconnecting_AnAttachedClient_CanStillLetGo()
    {
        await using var h = new Harness();
        var session = h.Open();
        session.ChangeState(SessionState.Reconnecting);

        Error(await h.CallAsync("attach_framebuffer_send_pointer", """{"x":1,"y":2,"kind":"release"}""", session)).Should().BeNull();
        Error(await h.CallAsync("attach_framebuffer_send_key", """{"keysym":"65","kind":"release"}""", session)).Should().BeNull();

        h.Recorder.Actions.Should().Equal("Release Left 1,2", "Release 65");
    }
}
