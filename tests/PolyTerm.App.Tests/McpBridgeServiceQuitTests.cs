using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Stopping the bridge as PolyTerm does when it quits, on the UI thread, while a real dialog waits for the user
/// (issue #924). The dialog can't end before the UI thread is free again, so the bridge mustn't wait for it.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceQuitTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Warnings : ILogger<McpBridgeService>
    {
        public ConcurrentQueue<string> All { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) All.Enqueue(formatter(state, exception));
        }
    }

    /// <param name="createFirst">Whether the open dialog is connection_create's, with the approval prompt queued behind it, or the other way round.</param>
    /// <param name="windowCloses">As when the user quits. The main window takes its dialogs with it, before the bridge stops.</param>
    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Dispose_OnTheUIThread_DoesNotWaitForAnOpenDialog_AndNothingItAskedAboutRuns(bool createFirst, bool windowCloses)
    {
        var policy = App.Settings.McpApprovalPolicy;
        App.Settings.McpApprovalPolicy = "Prompt";
        var auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");
        try
        {
            var owner = new Window();
            owner.Show();
            var shown = new List<Window>();

            var protocols = NewConnectionDraftTests.Protocols("ssh");
            var web = new ConnectionProfile { Name = "web", ProtocolId = "ssh" };
            var profiles = new Mock<IProfileStore>();
            profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([web]);
            profiles.Setup(p => p.ResolveAsync(web.Id, It.IsAny<CancellationToken>())).ReturnsAsync(web);
            var sessions = new Mock<ISessionManager>();

            var gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance,
                async (_, _, detail, ct) => ApprovalDecision.ByUser(await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var dialog = new ConfirmDialog("MCP approval required", detail, "Connect", destructive: false);
                    shown.Add(dialog);
                    return ApprovalGateService.ShowDialogAsync(dialog, owner, ct);
                }) is true),
                async (draft, ct) =>
                {
                    var saved = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var tree = new ConnectionTreeViewModel(profiles.Object, sessions.Object, protocols, new FakeComPortWatcher());
                        var dialog = new NewConnectionWindow { DataContext = new NewConnectionViewModel(profiles.Object, tree, protocols, draft: draft) };
                        shown.Add(dialog);
                        return ApprovalGateService.ShowNewConnectionAsync(dialog, owner, ct);
                    });
                    return (ApprovalDecision.ByUser(saved is not null), saved);
                });

            var log = new Warnings();
            var pipeName = TestPipe.NewName();
            var bridge = new McpBridgeService(sessions.Object, profiles.Object, gate, log, pipeName, auditPath, protocols: protocols);
            bridge.Start();
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(Ct).WaitAsync(Soon, Ct);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);

            Task SendAsync(int id, string method, object args) =>
                writer.WriteLineAsync(JsonSerializer.Serialize(new { id, method, @params = args })).WaitAsync(Soon, Ct);
            Task OpenAsync(int id) => SendAsync(id, "connection_open", new { profile_id = web.Id });
            Task CreateAsync(int id) => SendAsync(id, "connection_create", new { protocol = "ssh", name = "new", host = "new.test" });

            await (createFirst ? CreateAsync(1) : OpenAsync(1));
            await UntilAsync(() => shown.Count == 1 && shown[0].IsVisible);
            await (createFirst ? OpenAsync(2) : CreateAsync(2));
            // Answered after the second call was read, which then has to wait for the first one's dialog.
            await SendAsync(3, "session_list", new { });
            (await reader.ReadLineAsync(Ct).AsTask().WaitAsync(Soon, Ct)).Should().StartWith("""{"id":3,""");

            if (windowCloses) owner.Close();
            bridge.Dispose();

            log.All.Should().BeEmpty("nothing should have held it up");
            if (!OperatingSystem.IsWindows()) File.Exists(McpPipeServer.DescribePipeEndpoint(pipeName)).Should().BeFalse();
            var audit = File.ReadAllLines(auditPath).Select(l => JsonSerializer.Deserialize<JsonElement>(l))
                .Where(e => e.GetProperty("event").GetString() == "end" && e.GetProperty("tool").GetString() != "session_list").ToList();
            audit.Select(e => e.GetProperty("tool").GetString()).Should().BeEquivalentTo("connection_open", "connection_create");
            audit.Should().OnlyContain(e => !e.GetProperty("success").GetBoolean()
                && e.GetProperty("error").GetString() == "PolyTerm quit while waiting for the user.");

            // And if the UI thread does go on, the dialog closes and the one behind it never opens.
            await UntilAsync(() => !shown[0].IsVisible);
            Dispatcher.UIThread.RunJobs();
            shown.Should().ContainSingle();
            sessions.Verify(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
            profiles.Verify(p => p.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()), Times.Never);
            if (!windowCloses) owner.Close();
        }
        finally
        {
            App.Settings.McpApprovalPolicy = policy;
            File.Delete(auditPath);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, Ct);
        }
        condition().Should().BeTrue();
    }
}
