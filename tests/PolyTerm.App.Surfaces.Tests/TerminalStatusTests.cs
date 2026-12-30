using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using PolyTerm.Terminal;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>Clearing the status of a program that crashed, once the shell has the terminal back (issue #871).</summary>
public sealed class TerminalStatusTests : IDisposable
{
    private sealed class Channel : ITerminalChannel
    {
        public volatile object? Front; // a bool, or null
        public int Asked;
        public bool? ShellInFront { get { Interlocked.Increment(ref Asked); return (bool?)Front; } }
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void Report(string state) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes($"\u001b]7501;state={state}\a"));
    }

    private readonly Channel _channel = new();
    private readonly TerminalStatus _status;
    private ProgramStatus _latest = ProgramStatus.None;

    public TerminalStatusTests() =>
        _status = new TerminalStatus(_channel, s => Volatile.Write(ref _latest, s), TimeSpan.FromMilliseconds(20));

    public void Dispose() => _status.Dispose();

    private ProgramState Now => Volatile.Read(ref _latest).State;

    // Long enough for several checks.
    private static Task Checks() => Task.Delay(300, TestContext.Current.CancellationToken);

    private async Task Until(ProgramState state)
    {
        for (var i = 0; i < 500 && Now != state; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Now.Should().Be(state);
    }

    [Theory]
    [InlineData("working", ProgramState.Working)]
    [InlineData("blocked", ProgramState.Blocked)]
    [InlineData("idle", ProgramState.Idle)]
    public async Task ItGoes_OnceTheShellIsBackInFront(string reported, ProgramState state)
    {
        _channel.Front = false;
        _channel.Report(reported);
        await Checks();
        Now.Should().Be(state, "the program is still there");

        _channel.Front = true;
        await Until(ProgramState.None);
    }

    [Theory]
    [InlineData("done", ProgramState.Done)]
    [InlineData("error", ProgramState.Error)]
    public async Task AResultStays_AndNothingIsCheckedAnyMore(string reported, ProgramState state)
    {
        _channel.Front = false;
        _channel.Report("working");
        _channel.Report(reported);
        _channel.Front = true;
        await Checks();
        Now.Should().Be(state);

        var asked = _channel.Asked;
        await Checks();
        _channel.Asked.Should().Be(asked);
    }

    [Fact]
    public async Task AReportFromTheShellItself_Stays_UntilAProgramHasComeAndGone()
    {
        _channel.Front = true;
        _channel.Report("working");
        await Checks();
        Now.Should().Be(ProgramState.Working);

        _channel.Front = false;
        await Checks();
        _channel.Front = true;
        await Until(ProgramState.None);
    }

    [Fact]
    public async Task WhereItCantBeTold_ItStays()
    {
        _channel.Report("working");
        await Checks();
        Now.Should().Be(ProgramState.Working);
        _channel.Asked.Should().BeLessThan(5, "nothing keeps asking");
    }

    [Fact]
    public async Task OnceDisposed_NothingIsChecked()
    {
        _channel.Front = false;
        _channel.Report("working");
        _status.Dispose();
        var asked = _channel.Asked;
        await Checks();
        _channel.Asked.Should().Be(asked);
    }
}
