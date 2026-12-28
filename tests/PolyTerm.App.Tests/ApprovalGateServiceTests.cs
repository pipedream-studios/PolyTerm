using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <c>ApprovalGateService.ResolvePolicy</c> directly (bumped from private to internal for
/// exactly this purpose) — the "per-connection setting wins, else global default" resolution logic,
/// without touching the actual <c>ConfirmDialog</c> prompt (that part is genuine UI, see docs/testing.md).
/// Mutates the real <see cref="App.Settings"/> singleton to control the "global default" side of the
/// comparison — in the <c>AppSettings</c> xUnit collection (see <see cref="AppSettingsTestCollection"/>)
/// along with every other test class that touches <c>App.Settings</c>, so they never run concurrently
/// with each other and can't observe one another's transient mutations.
/// </summary>
[Collection("AppSettings")]
public sealed class ApprovalGateServiceTests
{
    private static ConnectionProfile ProfileWithPolicy(string? mcpPolicy)
    {
        var settings = new Dictionary<string, JsonElement>();
        if (mcpPolicy is not null)
            settings["mcpPolicy"] = JsonSerializer.SerializeToElement(mcpPolicy);
        return new ConnectionProfile { Name = "Test", ProtocolId = "ssh", Settings = settings };
    }

    [Theory]
    [InlineData("Allow")]
    [InlineData("Deny")]
    [InlineData("Prompt")]
    public void PerConnectionPolicy_Wins_RegardlessOfGlobalDefault(string perConnectionPolicy)
    {
        App.Settings.McpApprovalPolicy = perConnectionPolicy == "Allow" ? "Deny" : "Allow"; // deliberately opposite
        var profile = ProfileWithPolicy(perConnectionPolicy);

        ApprovalGateService.ResolvePolicy(profile).Should().Be(perConnectionPolicy);
    }

    [Fact]
    public void NoPerConnectionPolicy_FallsBackToGlobalDefault()
    {
        App.Settings.McpApprovalPolicy = "Allow";
        var profile = ProfileWithPolicy(null);

        ApprovalGateService.ResolvePolicy(profile).Should().Be("Allow");
    }

    [Theory]
    [InlineData("Inherit")] // what the New/Edit Connection dialog omits rather than ever actually writes
    [InlineData("Bogus")]
    [InlineData("")]
    public void UnrecognizedPerConnectionValue_FallsBackToGlobalDefault(string unrecognizedValue)
    {
        App.Settings.McpApprovalPolicy = "Deny";
        var profile = ProfileWithPolicy(unrecognizedValue);

        ApprovalGateService.ResolvePolicy(profile).Should().Be("Deny");
    }

    [Fact]
    public void WrongJsonValueKind_FallsBackToGlobalDefault()
    {
        App.Settings.McpApprovalPolicy = "Prompt";
        var profile = new ConnectionProfile
        {
            Name = "Test", ProtocolId = "ssh",
            Settings = new Dictionary<string, JsonElement> { ["mcpPolicy"] = JsonSerializer.SerializeToElement(42) },
        };

        ApprovalGateService.ResolvePolicy(profile).Should().Be("Prompt");
    }

    [Theory]
    [InlineData("Allow", true)]
    [InlineData("Deny", false)]
    public async Task CheckAsync_UnderAnAllowOrDenyPolicy_DecidesByPolicy_WithoutPrompting(string policy, bool allowed)
    {
        var gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance);

        var decision = await gate.CheckAsync(McpAction.TerminalExecute, ProfileWithPolicy(policy), "ls", TestContext.Current.CancellationToken);

        decision.Should().Be(new ApprovalDecision(allowed, policy, Prompted: false));
        decision.DecidedBy.Should().Be("policy");
    }

    private sealed class GateLogger : ILogger<ApprovalGateService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task CheckAsync_ShowsTheCommandInThePrompt_ButLeavesItOutOfTheLog()
    {
        var logger = new GateLogger();
        string? shown = null;
        var gate = new ApprovalGateService(logger, (_, _, detail, _) =>
        {
            shown = detail;
            return Task.FromResult(new ApprovalDecision(true, "Prompt", Prompted: true));
        });

        await gate.CheckAsync(McpAction.TerminalExecute, ProfileWithPolicy("Prompt"), "login -p hunter2", TestContext.Current.CancellationToken);

        shown.Should().Be("login -p hunter2", "the user has to see what they approve");
        logger.Messages.Should().ContainSingle().Which.Should()
            .Contain("TerminalExecute").And.Contain("allowed").And.NotContain("hunter2").And.NotContain("login");
    }

    /// <summary>A gate whose "dialogs" stay open until the test answers them (issue #414).</summary>
    private sealed class FakeDialogs
    {
        private readonly object _lock = new();
        private readonly List<(string Detail, TaskCompletionSource<ApprovalDecision> Answer)> _shown = [];

        public ApprovalGateService Gate { get; }

        public FakeDialogs() => Gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance, async (_, _, detail, ct) =>
        {
            var answer = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock) { _shown.Add((detail, answer)); }
            return await answer.Task.WaitAsync(ct);
        });

        public string[] Shown
        {
            get { lock (_lock) { return [.. _shown.Select(s => s.Detail)]; } }
        }

        public void Answer(int index, bool approve)
        {
            lock (_lock) { _shown[index].Answer.SetResult(ApprovalDecision.ByUser(approve)); }
        }

        public Task<ApprovalDecision> Ask(string detail, CancellationToken? ct = null, string policy = "Prompt") =>
            Gate.CheckAsync(McpAction.TerminalExecute, ProfileWithPolicy(policy), detail, ct ?? TestContext.Current.CancellationToken);

        public async Task WaitForShownAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Shown.Length < count && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Shown.Should().HaveCount(count);
        }
    }

    [Fact]
    public async Task CheckAsync_ShowsOneDialogAtATime()
    {
        var dialogs = new FakeDialogs();

        var first  = dialogs.Ask("first");
        var second = dialogs.Ask("second");
        await Task.Delay(200, TestContext.Current.CancellationToken);

        dialogs.Shown.Should().Equal("first");

        dialogs.Answer(0, approve: true);
        (await first).Allowed.Should().BeTrue();
        await dialogs.WaitForShownAsync(2);

        dialogs.Answer(1, approve: false);
        (await second).Allowed.Should().BeFalse();
    }

    [Theory]
    [InlineData("Allow", true)]
    [InlineData("Deny", false)]
    public async Task CheckAsync_UnderAnAllowOrDenyPolicy_DoesNotWaitForAnOpenDialog(string policy, bool allowed)
    {
        var dialogs = new FakeDialogs();
        var open = dialogs.Ask("open");

        var decision = await dialogs.Ask("by policy", policy: policy).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        decision.Allowed.Should().Be(allowed);
        dialogs.Answer(0, approve: true);
        await open;
    }

    [Fact]
    public async Task CheckAsync_CancelledWhileWaitingItsTurn_NeverShowsADialog_AndDoesNotBlockLaterOnes()
    {
        var dialogs = new FakeDialogs();
        var first = dialogs.Ask("first");

        using var cts = new CancellationTokenSource();
        var cancelled = dialogs.Ask("cancelled", cts.Token);
        await cts.CancelAsync();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();

        dialogs.Answer(0, approve: true);
        await first;
        var third = dialogs.Ask("third");
        await dialogs.WaitForShownAsync(2);

        dialogs.Shown.Should().Equal("first", "third");
        dialogs.Answer(1, approve: true);
        await third;
    }

    [Fact]
    public async Task CheckAsync_CancelledWhileDialogIsOpen_CancelsPrompt_AndUnblocksNextDialog()
    {
        var dialogs = new FakeDialogs();
        using var cts = new CancellationTokenSource();
        var first  = dialogs.Ask("first", cts.Token);
        var second = dialogs.Ask("second");
        await dialogs.WaitForShownAsync(1);

        await cts.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();

        await dialogs.WaitForShownAsync(2);
        dialogs.Shown.Should().Equal("first", "second");
        dialogs.Answer(1, approve: true);
        (await second).Allowed.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task ShowDialogAsync_WhenCancelled_ClosesOpenConfirmDialogAndThrows()
    {
        var owner = new Window();
        owner.Show();

        var dialog = new ConfirmDialog("MCP approval required", "Run ls?", actionLabel: "Run", destructive: false);
        var closed = false;
        dialog.Closed += (_, _) => closed = true;

        using var cts = new CancellationTokenSource();
        var promptTask = ApprovalGateService.ShowDialogAsync(dialog, owner, cts.Token);

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => promptTask).Should().ThrowAsync<OperationCanceledException>();
        closed.Should().BeTrue("cancelling the call must close the open approval dialog");
    }

    [Fact]
    public void ApprovalDecision_ReportsWhoDecided_AndWhyItWasDenied()
    {
        ApprovalDecision.ByUser(true).DecidedBy.Should().Be("user");
        ApprovalDecision.ByPolicy("Allow").DecidedBy.Should().Be("policy");

        ApprovalDecision.ByUser(false).DenialReason.Should().Contain("rejected it at the approval prompt");
        ApprovalDecision.ByPolicy("Deny").DenialReason.Should().Contain("policy is Deny");
        ApprovalDecision.NoWindowToPrompt.Should().Be(new ApprovalDecision(false, "Prompt", Prompted: false));
        ApprovalDecision.NoWindowToPrompt.DenialReason.Should().Contain("no main window").And.Contain("fail closed");
    }

    [Fact]
    public void ApprovalDecision_ToResponse_SerializesAsPolicyAndDecidedBy()
    {
        JsonSerializer.Serialize(ApprovalDecision.ByUser(true).ToResponse())
            .Should().Be("""{"policy":"Prompt","decided_by":"user"}""");
        JsonSerializer.Serialize(ApprovalDecision.ByPolicy("Allow").ToResponse())
            .Should().Be("""{"policy":"Allow","decided_by":"policy"}""");
    }
}
