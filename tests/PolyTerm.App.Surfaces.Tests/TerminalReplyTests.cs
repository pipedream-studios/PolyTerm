using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>Sending the emulator's answers to the session that asked (issue #859).</summary>
public sealed class TerminalReplyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private sealed class FakeChannel(Func<string, Task>? onSend = null) : ITerminalChannel
    {
        public readonly BlockingCollection<string> Sent = [];
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public string TerminalType => "xterm-256color";
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;

        public async ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            var text = Encoding.ASCII.GetString(data.Span);
            Sent.Add(text, ct);
            if (onSend is not null) await onSend(text);
        }

        public void Output(string text) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes(text));

        public string Next()
        {
            Sent.TryTake(out var text, Limit).Should().BeTrue("a reply should have been sent");
            return text!;
        }
    }

    [Fact]
    public void Replies_GoToTheSessionThatAsked_InOrder()
    {
        var asked = new FakeChannel();
        var other = new FakeChannel();
        TerminalChannelState.For(asked, 80, 24);
        TerminalChannelState.For(other, 80, 24);

        asked.Output("\u001b[6nab\u001b[6n\u001b[5n");

        new[] { asked.Next(), asked.Next(), asked.Next() }.Should().Equal("\u001b[1;1R", "\u001b[1;3R", "\u001b[0n");
        other.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task ASendThatBlocks_DoesNotHoldUpOutput_OrPileUpReplies()
    {
        using var release = new ManualResetEventSlim();
        var channel = new FakeChannel(_ => { release.Wait(Limit); return Task.CompletedTask; });
        var state = TerminalChannelState.For(channel, 80, 24);

        channel.Output("\u001b[6n");
        channel.Next(); // that send is now blocked
        var output = Task.Run(() => channel.Output(string.Concat(Enumerable.Repeat("\u001b[6n", 1000)) + "still shown"),
            TestContext.Current.CancellationToken);
        await output.WaitAsync(Limit, TestContext.Current.CancellationToken); // output must not wait for the send
        lock (state.Lock) state.Emulator.CursorCol.Should().Be("still shown".Length);

        release.Set();
        for (var i = 0; i < TerminalChannelState.MaxWaitingReplies; i++) channel.Next();
        channel.Output("\u001b[5n"); // anything more of the 1000 would come before this
        channel.Next().Should().Be("\u001b[0n");
    }

    [Fact]
    public void AfterASendFails_TheNextReplyIsStillSent()
    {
        var channel = new FakeChannel(text => text.EndsWith('R') ? throw new IOException("gone") : Task.CompletedTask);
        TerminalChannelState.For(channel, 80, 24);

        channel.Output("\u001b[6n");
        channel.Next().Should().Be("\u001b[1;1R");
        channel.Output("\u001b[5n");
        channel.Next().Should().Be("\u001b[0n");
    }
}
