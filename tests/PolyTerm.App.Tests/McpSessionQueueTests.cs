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
}
