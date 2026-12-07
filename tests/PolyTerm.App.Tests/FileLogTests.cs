using AwesomeAssertions;
using MarcusW.VncClient.Protocol.Implementation.Services.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers issue #366: what <see cref="FileLog"/> writes, configured the way the app configures logging.</summary>
public sealed class FileLogTests : IDisposable
{
    // Tests read and delete the log files right after Dispose, so give a loaded CI runner enough time
    // for rolling and clean-up to finish rather than giving up at the 2 s production exit timeout (#468).
    private static readonly TimeSpan TestCloseTimeout = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"polyterm-filelog-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void WritesTimestampLevelCategoryAndMessage_ToAFileNamedForTheProcess()
    {
        Write(LogLevel.Information, factory =>
            factory.CreateLogger("Some.Category").LogWarning("Lost {Host} after {Seconds} s", "example.test", 30));

        var file = Directory.GetFiles(_dir).Should().ContainSingle().Which;
        Path.GetFileName(file).Should().MatchRegex(@"^polyterm-p4242-\d{8}\.log$");
        File.ReadAllLines(file).Should().ContainSingle().Which.Should().MatchRegex(
            @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[WRN\] Some\.Category: Lost example\.test after 30 s$");
    }

    [Fact]
    public void WritesValuesWithoutQuotes()
    {
        Write(LogLevel.Information, factory => factory.CreateLogger("Some.Category").LogInformation(
            "{Text} {Enum} {Id} {Missing} {Address}",
            "some text", LogLevel.Debug, Guid.Empty, null, new Uri("https://example.test/path")));

        ReadLog().Should().Contain(
            "some text Debug 00000000-0000-0000-0000-000000000000 null https://example.test/path");
    }

    [Fact]
    public void LeavesOutEntriesBelowTheLevel()
    {
        Write(LogLevel.Information, factory =>
        {
            var logger = factory.CreateLogger("Some.Category");
            logger.LogDebug("too detailed");
            logger.LogInformation("detailed enough");
        });

        ReadLog().Should().Contain("detailed enough").And.NotContain("too detailed");
    }

    [Fact]
    public void Trace_ReachesTheFile()
    {
        Write(LogLevel.Trace, factory => factory.CreateLogger("Some.Category").LogTrace("the finest detail"));

        ReadLog().Should().Contain("[TRC] Some.Category: the finest detail");
    }

    // The VNC filters (issue #343) have to cover the file too. A provider-specific filter, which Serilog's
    // AddSerilog helper adds, would override them.
    [Theory]
    [InlineData(LogLevel.Debug, false, false)]
    [InlineData(LogLevel.Debug, true, false)]
    [InlineData(LogLevel.Trace, false, false)]
    [InlineData(LogLevel.Trace, true, true)]
    public void VncKeystrokes_OnlyReachTheFileWithTraceAndTheOptIn(LogLevel level, bool optedIn, bool expected)
    {
        Write(level, factory =>
        {
            factory.CreateLogger(typeof(RfbMessageSender).FullName!).LogDebug("KeyEvent keysym 0x61");
            factory.CreateLogger("Some.Category").LogWarning("something else");
        }, optedIn);

        ReadLog().Contains("keysym", StringComparison.Ordinal).Should().Be(expected);
    }

    [Fact]
    public void KeepsAMessageWithLineBreaksOnOneLine()
    {
        // Written as numbers so that this file holds none of these characters.
        const char escape = (char)0x1b;
        const char lineSeparator = (char)0x2028;
        var remote = "hello\r\n2026-01-01 00:00:00.000 +00:00 [ERR] Forged: line" + escape + "[2J" + lineSeparator + "end";

        Write(LogLevel.Information, factory => factory.CreateLogger("Some.Category").LogInformation("Remote said {Text}", remote));

        const string backslash = "\\";
        File.ReadAllLines(Directory.GetFiles(_dir).Single()).Should().ContainSingle().Which.Should().EndWith(
            @"Remote said hello\r\n2026-01-01 00:00:00.000 +00:00 [ERR] Forged: line"
            + backslash + "u001b[2J" + backslash + "u2028end");
    }

    [Fact]
    public void WritesAnExceptionIndentedUnderItsEntry()
    {
        Write(LogLevel.Information, factory => factory.CreateLogger("Some.Category")
            .LogError(new InvalidOperationException("first line\nsecond line"), "It failed"));

        var lines = File.ReadAllLines(Directory.GetFiles(_dir).Single());
        lines[0].Should().EndWith("[ERR] Some.Category: It failed");
        lines.Skip(1).Should().OnlyContain(line => line.StartsWith("    ", StringComparison.Ordinal));
        lines.Should().Contain("    System.InvalidOperationException: first line").And.Contain("    second line");
    }

    [Fact]
    public void StartsANewFileAtTheSizeLimit_AndKeepsTheTotalUnderTheCap()
    {
        const long fileLimit = 2_000;
        const long totalLimit = 8_000;

        using (var fileLog = FileLog.TryCreate(_dir, 4242, fileLimit, totalLimit, TestCloseTimeout)!)
        using (var logging = CreateServices(LogLevel.Information, fileLog))
        {
            var logger = logging.GetRequiredService<ILoggerFactory>().CreateLogger("Some.Category");
            for (var i = 0; i < 500; i++)
                logger.LogInformation("entry {Number} {Padding}", i, new string('x', 80));
        }

        var files = new DirectoryInfo(_dir).GetFiles();
        files.Should().HaveCountGreaterThan(1);
        // The sink writes the entry that crosses a file's limit in full, so allow one entry over.
        files.Sum(f => f.Length).Should().BeLessThanOrEqualTo(totalLimit + 200);
        ReadLog().Should().Contain("entry 499 ", "clean-up removes the oldest entries, not the newest");
    }

    [Fact]
    public void CleansUpOldFiles_WhenItOpensOne()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "polyterm-p1-20200101.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - LogFileCleanup.MaxAge - TimeSpan.FromHours(1));

        Write(LogLevel.Information, factory => factory.CreateLogger("Some.Category").LogInformation("new"));

        File.Exists(old).Should().BeFalse();
    }

    [Fact]
    public void OnlyTheOwnerCanReadTheFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions");
        if (OperatingSystem.IsWindows()) return; // for the platform analyzer

        Write(LogLevel.Information, factory => factory.CreateLogger("Some.Category").LogInformation("private"));

        File.GetUnixFileMode(Directory.GetFiles(_dir).Single())
            .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void ADirectoryThatCantBeCreated_DoesNotThrow()
    {
        File.WriteAllText(_dir, "a file where the log directory should go");
        try
        {
            var logging = () => Write(LogLevel.Information, factory =>
                factory.CreateLogger("Some.Category").LogInformation("nowhere to go"));

            logging.Should().NotThrow();
        }
        finally
        {
            File.Delete(_dir);
        }
    }

    [Fact]
    public void NoDirectory_MeansNoFileLog() => FileLog.TryCreate(null, 4242).Should().BeNull();

    [Fact]
    public void ClosingAfterACrash_WritesWhatWasQueuedThenTheException()
    {
        var fileLog = FileLog.TryCreate(_dir, 4242, closeTimeout: TestCloseTimeout)!;
        using var services = CreateServices(LogLevel.Information, fileLog);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Some.Category");
        FileLog.SetCurrent(fileLog);
        for (var i = 0; i < 1_000; i++)
            logger.LogInformation("entry {Number}", i);

        FileLog.CloseCurrentAfterCrash(new InvalidOperationException("boom"));

        var text = ReadLog();
        text.Should().Contain("entry 999").And.Contain("[CRT] PolyTerm.App.CrashLog: Unhandled exception");
        text.IndexOf("boom", StringComparison.Ordinal).Should().BeGreaterThan(text.IndexOf("entry 999", StringComparison.Ordinal));
        // Anything logged while the process winds down is ignored.
        var late = () => logger.LogError("after the close");
        late.Should().NotThrow();
        FileLog.CloseCurrent();
    }

    private void Write(LogLevel level, Action<ILoggerFactory> log, bool includeVncKeystrokes = false)
    {
        // Disposing the file log writes out the queue, so the files can be read afterwards.
        using var fileLog = FileLog.TryCreate(_dir, 4242, closeTimeout: TestCloseTimeout)!;
        using var services = CreateServices(level, fileLog, includeVncKeystrokes);
        log(services.GetRequiredService<ILoggerFactory>());
    }

    private static ServiceProvider CreateServices(LogLevel level, FileLog fileLog, bool includeVncKeystrokes = false) =>
        new ServiceCollection()
            .AddLogging(b => AppLogging.Configure(b, level, includeVncKeystrokes, fileLog))
            .BuildServiceProvider();

    private string ReadLog() => string.Concat(
        new DirectoryInfo(_dir).GetFiles("*.log").OrderBy(f => f.LastWriteTimeUtc).Select(f => File.ReadAllText(f.FullName)));
}
