using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Terminal;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>Program status, OSC 7501 revision 0.4, and OSC 9;4 progress (issue #863).</summary>
public class ProgramStatusTests
{
    private readonly TerminalEmulator _term = new(80, 24, 100, NullLogger<TerminalEmulator>.Instance);
    private readonly List<string> _replies = [];
    private int _changes;

    public ProgramStatusTests()
    {
        _term.Reply += (_, r) => _replies.Add(Encoding.ASCII.GetString(r));
        _term.StatusChanged += (_, _) => _changes++;
    }

    private void Osc(string body, string end = "\a") => _term.Feed(Encoding.UTF8.GetBytes($"\x1b]{body}{end}"));
    private ProgramState Report(string body) { Osc("7501;" + body); return _term.Status.State; }
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Theory]
    [InlineData("\a")]
    [InlineData("\x1b\\")]
    public void AnswersTheQuery_AndTakesAReport_WithEitherEnding(string end)
    {
        Osc("7501;?", end);
        Osc("7501;state=working:app=claude-code", end);
        Assert.Equal(["\x1b]7501;?\x1b\\"], _replies);
        Assert.Equal(new ProgramStatus(ProgramState.Working, App: "claude-code"), _term.Status);
    }

    [Theory]
    [InlineData("state=idle", ProgramState.Idle)]
    [InlineData("state=done", ProgramState.Done)]
    [InlineData("state=error", ProgramState.Error)]
    [InlineData("state=blocked:kind=auth", ProgramState.Blocked)]
    [InlineData(" state = working ", ProgramState.Working)]
    [InlineData("state=idle:state=working", ProgramState.Working)]
    [InlineData("junk:=x:a=b;c:state=working", ProgramState.Working)]
    [InlineData("state=paused", ProgramState.None)]
    [InlineData("app=x", ProgramState.None)]
    [InlineData("state=working:app=a/b", ProgramState.Working)] // an app that isn't allowed counts as absent
    [InlineData("state=working:id=a//b", ProgramState.None)]
    [InlineData("state=working:id=a/b/c/d/e/f/g/h/i", ProgramState.None)]
    [InlineData("state=working:msg=!!!!", ProgramState.Working)] // a malformed pair is skipped
    [InlineData("state=working:msg=A", ProgramState.None)]       // base64 that doesn't decode discards the report
    [InlineData("state=working:msg=/w==", ProgramState.None)]    // not UTF-8
    [InlineData("state=working:abcdefghijklmnopq=1", ProgramState.None)]
    public void States(string body, ProgramState want) => Assert.Equal(want, Report(body));

    [Fact]
    public void Messages_AreCheckedAndDisarmed()
    {
        Report("state=blocked:kind=permission:msg=" + B64("Run \u202Erm\u202C?").TrimEnd('='));
        Assert.Equal("Run rm?", _term.Status.Message);
        Assert.Equal("permission", _term.Status.Kind);
        Report("state=done:msg=" + B64("a\nb"));
        Assert.Equal(ProgramState.Blocked, _term.Status.State);
        Report("state=done:msg=" + new string('A', 2736));
        Assert.Equal(ProgramState.Blocked, _term.Status.State);
        Report("state=working:progress=101");
        Assert.Null(_term.Status.Progress);
    }

    [Fact]
    public void TheRecordThatNeedsTheUserWins_AndClearTakesChildren()
    {
        Report("state=working");
        Report("state=blocked:id=eu/west");
        Assert.Equal(ProgramState.Blocked, Report("state=done:id=us"));
        Assert.Equal(ProgramState.Working, Report("state=clear:id=eu"));
        Assert.Equal(ProgramState.None, Report("state=clear"));
    }

    [Fact]
    public void ShellPromptAndReset()
    {
        Report("state=working");
        Osc("133;A;aid=1");
        Assert.Equal(ProgramState.None, _term.Status.State);
        Report("state=done");
        Osc("133;A");
        _term.Feed("\x1b[!p\x1b[?1049h\x1b[?1049l"u8);
        Assert.Equal(ProgramState.Done, _term.Status.State);
        _term.Feed("\u001bc"u8);
        Assert.Equal(ProgramState.None, _term.Status.State);
    }

    [Fact]
    public void Progress_IsWorking_ButNeverReplacesAProgramsOwnReport()
    {
        Osc("9;4;1;40");
        Assert.Equal(new ProgramStatus(ProgramState.Working, Progress: 40), _term.Status);
        Osc("9;4;2;40");
        Assert.Equal(ProgramState.Error, _term.Status.State);
        Osc("9;4;0;");
        Assert.Equal(ProgramState.None, _term.Status.State);
        Osc("9;hello");
        Assert.Equal(ProgramState.None, _term.Status.State);
        Report("state=blocked");
        Osc("9;4;3");
        Osc("9;4;0");
        Assert.Equal(ProgramState.Blocked, _term.Status.State);
    }

    [Fact]
    public void AFlood_KeepsNoMoreThanTheLimit_AndRepeatsRaiseNothing()
    {
        for (var i = 0; i < 100_000; i++) Report("state=working:id=r" + i);
        Assert.Equal(1, _changes);
        Report("state=clear");
        Assert.Equal(2, _changes);
    }
}
