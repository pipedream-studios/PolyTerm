using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="McpSessionQueue"/>: one call at a time per session, first in, first out (issue #414).</summary>
public sealed class McpSessionQueueTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private static Task Turn(McpSessionQueue.Ticket ticket) =>
        ticket.WaitAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheFirstCall_RunsStraightAway_AndTheNextWaitsForIt()
    {
        var queue = new McpSessionQueue();
        var session = Guid.NewGuid();

        var first  = queue.Enter(session);
        var second = queue.Enter(session);

        Turn(first).IsCompleted.Should().BeTrue();
        var waiting = Turn(second);
        waiting.IsCompleted.Should().BeFalse();

        first.Dispose();
        await waiting.WaitAsync(Soon, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void DifferentSessions_DoNotWaitForEachOther()
    {
        var queue = new McpSessionQueue();

        using var first = queue.Enter(Guid.NewGuid());
        using var other = queue.Enter(Guid.NewGuid());

        Turn(other).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task ACallThatGivesUp_DoesNotLetTheOneBehindItStartEarly()
    {
        var queue = new McpSessionQueue();
        var session = Guid.NewGuid();
        var running = queue.Enter(session);
        var givesUp = queue.Enter(session);
        var behind  = queue.Enter(session);
        var waiting = Turn(behind);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => givesUp.WaitAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        givesUp.Dispose();

        await Task.Delay(100, TestContext.Current.CancellationToken);
        waiting.IsCompleted.Should().BeFalse("the first call is still running");

        running.Dispose();
        await waiting.WaitAsync(Soon, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AFinishedSession_IsForgotten()
    {
        var queue = new McpSessionQueue();
        var session = Guid.NewGuid();
        var first  = queue.Enter(session);
        var second = queue.Enter(session);

        second.Dispose(); // gave up while the first was still running
        queue.ActiveSessions.Should().Be(1);

        first.Dispose();
        first.Dispose(); // twice is harmless

        var deadline = DateTime.UtcNow + Soon;
        while (queue.ActiveSessions > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        queue.ActiveSessions.Should().Be(0);

        using var later = queue.Enter(session);
        Turn(later).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task BesideARunningTask_OnlyCallsThatMay_GoAhead_InOrder()
    {
        var queue = new McpSessionQueue();
        var session = Guid.NewGuid();
        var task        = queue.Enter(session);
        var nextCommand = queue.Enter(session);

        var tooEarly = queue.Enter(session, mayRunBeside: true);
        task.LetOthersRunBeside();
        var firstKeys  = queue.Enter(session, mayRunBeside: true);
        var secondKeys = queue.Enter(session, mayRunBeside: true);
        var command    = queue.Enter(session);

        Turn(firstKeys).IsCompleted.Should().BeTrue();
        var second = Turn(secondKeys);
        second.IsCompleted.Should().BeFalse("keys are sent in the order they were asked for");
        firstKeys.Dispose();
        await second.WaitAsync(Soon, TestContext.Current.CancellationToken);

        Turn(nextCommand).IsCompleted.Should().BeFalse();
        Turn(tooEarly).IsCompleted.Should().BeFalse("it took its place before the task let others by");
        Turn(command).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task TheNextCommand_AlsoWaitsForCallsBesideTheTask_AndNewOnesQueueBehindIt()
    {
        var queue = new McpSessionQueue();
        var session = Guid.NewGuid();
        var task        = queue.Enter(session);
        var nextCommand = queue.Enter(session);
        task.LetOthersRunBeside();
        var keys = queue.Enter(session, mayRunBeside: true);

        task.Dispose();
        var next = Turn(nextCommand);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        next.IsCompleted.Should().BeFalse("keys meant for the task's command mustn't reach the next one");

        var lateKeys = queue.Enter(session, mayRunBeside: true);
        keys.Dispose();
        await next.WaitAsync(Soon, TestContext.Current.CancellationToken);
        var late = Turn(lateKeys);
        late.IsCompleted.Should().BeFalse("the task is over, so it's an ordinary call again");

        nextCommand.LetOthersRunBeside();
        nextCommand.Dispose();
        await late.WaitAsync(Soon, TestContext.Current.CancellationToken);
        lateKeys.Dispose();
        lateKeys.LetOthersRunBeside(); // after leaving: nothing to open

        using var after = queue.Enter(session, mayRunBeside: true);
        await Turn(after).WaitAsync(Soon, TestContext.Current.CancellationToken);
        using var last = queue.Enter(session, mayRunBeside: true);
        Turn(last).IsCompleted.Should().BeFalse();
    }
}
