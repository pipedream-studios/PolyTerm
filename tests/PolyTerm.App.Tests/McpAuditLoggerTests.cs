using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="McpAuditLogger"/> in a folder of its own (never the user's real <c>mcp-audit.log</c>).</summary>
public sealed class McpAuditLoggerTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _folder = Directory.CreateTempSubdirectory("polyterm-test-audit-").FullName;
    private readonly Clock _clock = new();

    private string LogPath => Path.Combine(_folder, "mcp-audit.log");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static JsonElement[] Entries(string path) =>
        [.. File.ReadAllLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line))];

    private string[] RolledFiles() =>
        [.. Directory.GetFiles(_folder, "mcp-audit-*.log").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private string AddRolled(DateTimeOffset written, int bytes)
    {
        var path = Path.Combine(_folder, $"mcp-audit-{written:yyyyMMdd-HHmmssfff}.log");
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
        return Path.GetFileName(path);
    }

    [Fact]
    public void ACall_HasAnEntryWhenItStarts_AndOneWhenItEnds()
    {
        var audit = new McpAuditLogger(LogPath);

        var call = audit.Begin("terminal_execute", "abc-123", "my-server", "{command=ls}");

        var start = Entries(LogPath).Should().ContainSingle().Subject;
        start.GetProperty("event").GetString().Should().Be("start");
        start.GetProperty("call").GetString().Should().Be(call.Id);
        start.GetProperty("tool").GetString().Should().Be("terminal_execute");
        start.GetProperty("session_id").GetString().Should().Be("abc-123");
        start.GetProperty("profile").GetString().Should().Be("my-server");
        start.GetProperty("detail").GetString().Should().Be("{command=ls}");

        call.Decided(ApprovalDecision.ByUser(true), "my-server");
        call.Command = new TerminalExecuteResult { Text = "secret output", ExitCode = 2, Shell = "posix", Approval = new { } };
        call.End(success: true);

        var end = Entries(LogPath).Should().HaveCount(2).And.Subject.Last();
        end.GetProperty("event").GetString().Should().Be("end");
        end.GetProperty("call").GetString().Should().Be(call.Id);
        end.GetProperty("success").GetBoolean().Should().BeTrue();
        end.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        end.GetProperty("approval").GetRawText().Should().Be("""{"allowed":true,"policy":"Prompt","decided_by":"user"}""");
        end.GetProperty("exit_code").GetInt32().Should().Be(2);
        File.ReadAllText(LogPath).Should().NotContain("secret output");
    }

    [Fact]
    public void ACall_EndsOnce()
    {
        var call = new McpAuditLogger(LogPath).Begin("session_list", null, null, "{}");

        call.End(success: false, "Denied.");
        call.End(success: true);

        Entries(LogPath).Should().HaveCount(2).And.Subject.Last().GetProperty("error").GetString().Should().Be("Denied.");
    }

    [Fact]
    public void AFileThatCannotBeWritten_DoesNotStopTheCall()
    {
        var audit = new McpAuditLogger(Path.Combine(_folder, "no-such-folder", "audit.log"));

        var act = () => audit.Record("session_list", null, null, "{}", success: true);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task TwoCopiesOfTheApp_CanWriteAtOnce()
    {
        McpAuditLogger[] copies = [new(LogPath), new(LogPath)];

        await Task.WhenAll(copies.Select(audit => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++) audit.Record("session_list", null, null, "{}", success: true);
        }, TestContext.Current.CancellationToken)));

        Entries(LogPath).Should().HaveCount(400);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheUser_CanReadIt(bool existed)
    {
        if (OperatingSystem.IsWindows()) return; // the folder's own permissions

        const UnixFileMode user = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (existed)
        {
            File.WriteAllText(LogPath, "{}\n");
            File.SetUnixFileMode(LogPath, user | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        new McpAuditLogger(LogPath).Record("session_list", null, null, "{}", success: true);

        File.GetUnixFileMode(LogPath).Should().Be(user);
    }

    [Fact]
    public void AFullFile_IsSetAside_AndNothingIsLost()
    {
        var audit = new McpAuditLogger(LogPath, _clock, maxFileBytes: 1000);

        for (var i = 0; i < 20; i++)
        {
            audit.Record("session_list", null, null, $"{{n={i}}}", success: true);
            _clock.Now += TimeSpan.FromSeconds(1);
        }

        RolledFiles().Should().HaveCountGreaterThan(1);
        new FileInfo(LogPath).Length.Should().BeLessThan(1400);
        RolledFiles().Select(f => Path.Combine(_folder, f)).Append(LogPath).SelectMany(Entries)
            .Where(e => e.GetProperty("event").GetString() == "start").Select(e => e.GetProperty("detail").GetString())
            .Should().Equal(Enumerable.Range(0, 20).Select(i => $"{{n={i}}}"));
    }

    [Fact]
    public void AFileWithEntriesOlderThanAMonth_IsSetAside()
    {
        var audit = new McpAuditLogger(LogPath, _clock);
        audit.Record("session_list", null, null, "{}", success: true);

        _clock.Now += TimeSpan.FromDays(29);
        audit.Record("session_list", null, null, "{}", success: true);
        RolledFiles().Should().BeEmpty();

        _clock.Now += TimeSpan.FromDays(2);
        audit.Record("session_list", null, null, "{}", success: true);
        RolledFiles().Should().ContainSingle();
        Entries(LogPath).Should().HaveCount(2);
    }

    [Fact]
    public void OldFiles_AreDeleted_ByAgeAndBySize_AndOthersAreLeft()
    {
        AddRolled(_clock.Now.AddDays(-366), 10);
        AddRolled(_clock.Now.AddDays(-50), 600); // over the limit, with the newer ones and room for the current one
        var kept = new[] { AddRolled(_clock.Now.AddDays(-40), 500), AddRolled(_clock.Now.AddDays(-30), 400) };
        var other = Path.Combine(_folder, "mcp-audit-notes.log");
        File.WriteAllText(other, "mine");
        File.SetLastWriteTimeUtc(other, _clock.Now.AddYears(-3).UtcDateTime);

        new McpAuditLogger(LogPath, _clock, maxFileBytes: 1000, maxTotalBytes: 2000).Record("session_list", null, null, "{}", success: true);

        RolledFiles().Should().BeEquivalentTo([.. kept, "mcp-audit-notes.log"]);
    }

    [Fact]
    public void ADamagedFile_IsStillWrittenTo()
    {
        File.WriteAllText(LogPath, "not JSON\n");

        new McpAuditLogger(LogPath).Record("session_list", null, null, "{}", success: true);

        File.ReadAllLines(LogPath).Should().HaveCount(3);
    }
}
