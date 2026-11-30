using AwesomeAssertions;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers issue #366: which files <see cref="LogFileCleanup"/> deletes.</summary>
public sealed class LogFileCleanupTests : IDisposable
{
    private const int OwnPid = 100;

    private static readonly DateTime Now = new(2026, 1, 31, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"polyterm-logcleanup-{Guid.NewGuid():N}");

    public LogFileCleanupTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void DeletesFilesNotWrittenForSevenDays()
    {
        Add("polyterm-p1-20260120.log", 10, TimeSpan.FromDays(7.1));
        Add("polyterm-p1-20260125.log", 10, TimeSpan.FromDays(6.9));

        Run(sizeLimit: 1_000);

        Remaining().Should().Equal("polyterm-p1-20260125.log");
    }

    [Fact]
    public void DeletesAnExpiredFile_EvenWhenItsProcessIsStillRunning()
    {
        Add("polyterm-p1-20260120.log", 10, TimeSpan.FromDays(8));

        Run(sizeLimit: 1_000, running: [1]);

        Remaining().Should().BeEmpty();
    }

    [Fact]
    public void OverTheSizeLimit_DeletesTheOldestFirst()
    {
        // The names sort the other way from the ages, so this fails if clean-up goes by name.
        Add("polyterm-p1-20260131.log", 400, TimeSpan.FromHours(3));
        Add("polyterm-p2-20260131.log", 400, TimeSpan.FromHours(2));
        Add("polyterm-p1-20260131_001.log", 400, TimeSpan.FromHours(1));

        Run(sizeLimit: 900);

        Remaining().Should().Equal("polyterm-p1-20260131_001.log", "polyterm-p2-20260131.log");
    }

    [Fact]
    public void KeepsTheCurrentFile_AndCountsItTowardsTheLimit()
    {
        var current = Add($"polyterm-p{OwnPid}-20260131_001.log", 800, TimeSpan.FromHours(5));
        Add($"polyterm-p{OwnPid}-20260131.log", 400, TimeSpan.FromHours(1));

        Run(sizeLimit: 1_000, current: current);

        Remaining().Should().Equal($"polyterm-p{OwnPid}-20260131_001.log");
    }

    [Fact]
    public void OverTheSizeLimit_SparesTheNewestFileOfAnotherRunningCopy()
    {
        Add("polyterm-p1-20260130.log", 400, TimeSpan.FromHours(30));
        Add("polyterm-p1-20260131.log", 400, TimeSpan.FromHours(3));
        Add("polyterm-p2-20260131.log", 400, TimeSpan.FromHours(2));

        Run(sizeLimit: 0, running: [1]);

        Remaining().Should().Equal("polyterm-p1-20260131.log");
    }

    [Fact]
    public void DoesNotSpareThisProcesssOwnEarlierFiles()
    {
        Add($"polyterm-p{OwnPid}-20260130.log", 400, TimeSpan.FromHours(30));

        Run(sizeLimit: 0, running: [OwnPid]);

        Remaining().Should().BeEmpty();
    }

    [Fact]
    public void LeavesOtherFilesAlone()
    {
        string[] others =
        [
            "crash-20200101-000000-000.log",
            "unobserved-task-exceptions.log",
            "polyterm-notes.log",
            "polyterm-p1-20200101.log.bak",
            "polyterm-p1-keep.log",
        ];
        foreach (var name in others)
            Add(name, 400, TimeSpan.FromDays(30));

        Run(sizeLimit: 0);

        Remaining().Should().BeEquivalentTo(others);
    }

    [Fact]
    public void AMissingDirectory_DoesNotThrow()
    {
        var missing = Path.Combine(_dir, "missing");

        var run = () => LogFileCleanup.Run(missing, Path.Combine(missing, "polyterm-p1-20260131.log"), OwnPid, 0, Now, _ => false);

        run.Should().NotThrow();
    }

    [Fact]
    public void IsProcessRunning_TellsARunningProcessFromAMissingOne()
    {
        LogFileCleanup.IsProcessRunning(Environment.ProcessId).Should().BeTrue();
        LogFileCleanup.IsProcessRunning(int.MaxValue).Should().BeFalse();
    }

    private string Add(string name, int bytes, TimeSpan age)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now - age);
        return path;
    }

    private void Run(long sizeLimit, string? current = null, int[]? running = null) => LogFileCleanup.Run(
        _dir, current ?? Path.Combine(_dir, $"polyterm-p{OwnPid}-29990101.log"), OwnPid, sizeLimit, Now,
        pid => running?.Contains(pid) == true);

    private List<string> Remaining() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList();
}
