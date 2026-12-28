using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="McpTaskStore"/> and <see cref="McpTask"/> (issue #825) with a clock the test moves.</summary>
public sealed class McpTaskStoreTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(30);

    private readonly ManualClock _clock = new();

    [Fact]
    public void Ids_AreLongAndDifferent()
    {
        var store = new McpTaskStore(_clock);
        var ids = Enumerable.Range(0, 50).Select(_ => store.TryCreate(RunLimit)!.Id).ToList();

        ids.Should().OnlyHaveUniqueItems().And.OnlyContain(id => id.Length == 32 && id.All(char.IsAsciiHexDigitLower));
        store.Find(ids[7])!.Id.Should().Be(ids[7]);
        store.Find("nope").Should().BeNull();
    }

    [Fact]
    public void AFinishedTask_IsKeptForAnHourAfterItEnds_AndAnUnfinishedOneForAsLongAsItTakes()
    {
        var store = new McpTaskStore(_clock);
        var task = store.TryCreate(RunLimit)!;

        _clock.Now += TimeSpan.FromHours(5);
        store.Find(task.Id).Should().BeSameAs(task);
        task.Complete("done");

        _clock.Now += TimeSpan.FromMinutes(59);
        store.Find(task.Id).Should().BeSameAs(task);
        _clock.Now += TimeSpan.FromMinutes(1);
        store.Find(task.Id).Should().BeNull();
        store.Count.Should().Be(0);
    }

    [Fact]
    public void WhenFull_TheTaskThatFinishedFirstMakesRoom_ButNeverAnUnfinishedOne()
    {
        var store = new McpTaskStore(_clock, maxTasks: 3);
        var working = store.TryCreate(RunLimit)!;
        var later   = store.TryCreate(RunLimit)!;
        var first   = store.TryCreate(RunLimit)!;
        first.Complete("1");
        _clock.Now += TimeSpan.FromSeconds(1);
        later.MarkCancelled("2");

        store.TryCreate(RunLimit).Should().NotBeNull();
        store.Find(first.Id).Should().BeNull();
        store.Find(later.Id).Should().NotBeNull();

        store.TryCreate(RunLimit).Should().NotBeNull();
        store.TryCreate(RunLimit).Should().BeNull("all three are unfinished");
        store.Find(working.Id).Should().NotBeNull();
    }

    [Fact]
    public void Snapshot_HasTheTimesAClientNeeds()
    {
        var task = new McpTaskStore(_clock).TryCreate(RunLimit)!;
        task.Report("Running.");
        var snapshot = Json(task);
        snapshot.EnumerateObject().Select(p => p.Name).Should().Equal(
            "task_id", "status", "status_message", "created_at", "last_updated_at", "ttl_ms", "poll_interval_ms");
        snapshot.GetProperty("status").GetString().Should().Be("working");
        snapshot.GetProperty("created_at").GetString().Should().Be("2026-12-28T09:00:00Z");
        snapshot.GetProperty("ttl_ms").GetInt64().Should().Be((long)TimeSpan.FromMinutes(90).TotalMilliseconds);
        snapshot.GetProperty("poll_interval_ms").GetInt32().Should().Be(2000);

        _clock.Now += TimeSpan.FromMinutes(10);
        Json(task).GetProperty("poll_interval_ms").GetInt32().Should().Be(10000);

        task.Complete(new { text = "ok" });
        _clock.Now += TimeSpan.FromMinutes(5);
        snapshot = Json(task);
        snapshot.GetProperty("status").GetString().Should().Be("completed");
        snapshot.GetProperty("result").GetProperty("text").GetString().Should().Be("ok");
        snapshot.GetProperty("last_updated_at").GetString().Should().Be("2026-12-28T09:10:00Z");
        snapshot.GetProperty("ttl_ms").GetInt64().Should().Be((long)TimeSpan.FromMinutes(70).TotalMilliseconds);
    }

    [Fact]
    public void AFinishedTask_DoesNotChange()
    {
        var task = new McpTaskStore(_clock).TryCreate(RunLimit)!;
        task.Fail("no");

        task.Complete("yes");
        task.MarkCancelled("stop");
        task.Report("busy");
        task.RequestCancel();

        task.Dropped.IsCancellationRequested.Should().BeFalse();
        var snapshot = Json(task);
        snapshot.GetProperty("status").GetString().Should().Be("completed");
        snapshot.GetProperty("error").GetString().Should().Be("no");
        snapshot.TryGetProperty("result", out _).Should().BeFalse();
    }

    [Fact]
    public void Cancelling_DropsTheCallBeforeItCommits_AndOnlyAsksItToStopAfterwards()
    {
        var store = new McpTaskStore(_clock);

        var early = store.TryCreate(RunLimit)!;
        early.RequestCancel();
        early.Dropped.IsCancellationRequested.Should().BeTrue();
        early.TryCommit().Should().BeFalse();

        var late = store.TryCreate(RunLimit)!;
        late.TryCommit().Should().BeTrue();
        late.RequestCancel();
        late.Dropped.IsCancellationRequested.Should().BeFalse();
        late.CancelRequested.Should().BeTrue();
        late.CancelRefused("Still running.");
        late.CancelRequested.Should().BeFalse("it can be asked again");
    }

    /// <summary>Whichever comes first, cancelling or the client having the result, decides (issue #826).</summary>
    [Theory]
    [InlineData("cancelled before commit", false, 0, "working")] // the call undoes it itself
    [InlineData("cancelled before complete", true, 1, "cancelled")]
    [InlineData("cancelled after complete", true, 1, "cancelled")]
    [InlineData("dropped after complete", true, 1, "cancelled")]
    [InlineData("cancelled after collect", true, 0, "completed")]
    public void AResultNobodyHasYet_IsUndoneByCancelling(string when, bool committed, int undone, string status)
    {
        var undos = 0;
        var task = new McpTaskStore(_clock).TryCreate(RunLimit)!;

        if (when == "cancelled before commit") task.RequestCancel();
        task.TryCommitUntilCollected("Undone.", () => undos++).Should().Be(committed);
        if (when == "cancelled before complete") task.RequestCancel();
        if (committed) task.Complete("session");
        if (when == "cancelled after collect") task.Collect().Result.Should().Be("session");
        if (when == "dropped after complete") task.Drop(); else task.RequestCancel();
        task.RequestCancel();

        undos.Should().Be(undone);
        var snapshot = task.Snapshot();
        snapshot.Status.Should().Be(status);
        snapshot.Result.Should().Be(status == "completed" ? "session" : null);
        snapshot.StatusMessage.Should().Be(status == "cancelled" ? "Undone." : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunningInBackground_IsRaisedOnce_WhenBothUnderWayAndPublished(bool publishedFirst)
    {
        var raised = 0;
        var task = new McpTaskStore(_clock).TryCreate(RunLimit)!;
        task.RunningInBackground = () => raised++;

        if (publishedFirst) task.Publish(); else task.MarkUnderWay();
        raised.Should().Be(0);
        if (publishedFirst) task.MarkUnderWay(); else task.Publish();
        task.Publish();
        raised.Should().Be(1);
    }

    [Fact]
    public void AKeptResult_HasTheEndOfALongText()
    {
        var result = new TerminalExecuteResult { Text = "0123456789", Shell = "posix", Approval = new { } };

        result.ForKeeping(10).Should().BeSameAs(result);
        result.ForKeeping(4).Text.Should().Be("[the first 6 characters of the output were left out]\n6789");
        (result with { Text = "ab\U0001F600c" }).ForKeeping(2).Text.Should().EndWith("\nc", "a character isn't cut in half");
    }

    private static JsonElement Json(McpTask task) => JsonSerializer.SerializeToElement(task.Snapshot());
}
