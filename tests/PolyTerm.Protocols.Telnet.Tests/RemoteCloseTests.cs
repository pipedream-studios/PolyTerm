using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Telnet.Tests;

/// <summary>
/// Issue #738: a raw, Telnet or rlogin session has to notice when the other end of the connection goes.
/// The server here is a bare listener, so each test decides exactly how the connection ends.
/// </summary>
public sealed class RemoteCloseTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public RemoteCloseTests() => _listener.Start();

    public void Dispose()
    {
        _listener.Stop();
        _cts.Dispose();
    }

    private sealed class UnusedHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            throw new InvalidOperationException("These protocols never evaluate a host key policy.");
    }

    private TcpSessionBase MakeSession(string protocol)
    {
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "remote-close", ProtocolId = protocol, Host = "127.0.0.1",
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            },
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        };
        return protocol switch
        {
            "raw"    => new RawSession(ctx, NullLogger<RawSession>.Instance),
            "telnet" => new TelnetSession(ctx, NullLogger<TelnetSession>.Instance),
            "rlogin" => new RloginSession(ctx, NullLogger<RloginSession>.Instance),
            _        => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
    }

    /// <summary>Connects <paramref name="session"/> and returns the server's end, past the rlogin handshake if there is one.</summary>
    private async Task<Socket> ConnectAsync(TcpSessionBase session)
    {
        var connecting = session.ConnectAsync(_cts.Token);
        var server = await _listener.AcceptSocketAsync(_cts.Token);
        if (session is RloginSession)
        {
            await server.ReceiveAsync(new byte[512], SocketFlags.None, _cts.Token);
            await server.SendAsync(new byte[] { 0 }, SocketFlags.None, _cts.Token);
        }
        await connecting;
        return server;
    }

    /// <summary>What a session reported, in order: output, errors and state changes.</summary>
    private sealed class Recording
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _events = [];

        public Task Ended => _ended.Task;
        public Exception? Error { get; private set; }

        public string[] Events
        {
            get { lock (_events) return [.. _events]; }
        }

        public Recording(TcpSessionBase session)
        {
            session.ErrorOccurred += (_, e) =>
            {
                Error = e.Exception;
                Add("error");
            };
            session.StateChanged += (_, e) =>
            {
                Add(e.Current.ToString());
                if (e.Current is SessionState.Closed or SessionState.Faulted) _ended.TrySetResult();
            };
            // Last, as this starts the read loop.
            session.Terminal!.OutputReceived += (_, data) => Add("output:" + Encoding.ASCII.GetString(data.Span));
        }

        private void Add(string e)
        {
            lock (_events) _events.Add(e);
        }
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("telnet")]
    [InlineData("rlogin")]
    public async Task ServerClosing_ClosesTheSession_AfterItsLastOutput(string protocol)
    {
        await using var session = MakeSession(protocol);
        using var server = await ConnectAsync(session);
        await server.SendAsync("bye"u8.ToArray(), SocketFlags.None, _cts.Token);
        server.Shutdown(SocketShutdown.Send);

        var recording = new Recording(session);
        await recording.Ended.WaitAsync(Timeout, _cts.Token);

        recording.Events.Should().Equal("output:bye", "Closing", "Closed");
        session.State.Should().Be(SessionState.Closed);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("telnet")]
    [InlineData("rlogin")]
    public async Task ConnectionReset_FaultsTheSession_AndSaysWhyFirst(string protocol)
    {
        await using var session = MakeSession(protocol);
        var server = await ConnectAsync(session);
        var recording = new Recording(session);

        server.LingerState = new LingerOption(true, 0); // closing now sends a reset
        server.Dispose();
        await recording.Ended.WaitAsync(Timeout, _cts.Token);

        recording.Events.Should().Equal(["error", "Faulted"],
            "the app stops listening for errors once the session has ended");
        recording.Error.Should().BeOfType<IOException>()
            .Which.Message.Should().StartWith("Lost connection to 127.0.0.1: ");
    }

    [Fact]
    public async Task OurOwnDisconnect_IsNotReportedAsTheServerClosing()
    {
        await using var session = MakeSession("raw");
        using var server = await ConnectAsync(session);
        var recording = new Recording(session);

        await session.DisconnectAsync(_cts.Token);
        await session.DisconnectAsync(_cts.Token);
        await Task.Delay(200, _cts.Token); // time for the read loop to end

        recording.Events.Should().Equal("Closing", "Closed");
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("telnet")]
    public async Task TypingAndResizing_AfterTheServerClosed_DoNothing(string protocol)
    {
        await using var session = MakeSession(protocol);
        var server = await ConnectAsync(session);
        var recording = new Recording(session);
        server.Dispose();
        await recording.Ended.WaitAsync(Timeout, _cts.Token);

        var act = async () =>
        {
            await session.Terminal!.SendInputAsync("x"u8.ToArray(), _cts.Token);
            await session.Terminal!.ResizeAsync(100, 30, _cts.Token);
        };

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RloginServerClosingDuringTheHandshake_FailsTheConnect()
    {
        await using var session = MakeSession("rlogin");
        var connecting = session.ConnectAsync(_cts.Token);
        using (var server = await _listener.AcceptSocketAsync(_cts.Token))
        {
            await server.ReceiveAsync(new byte[512], SocketFlags.None, _cts.Token);
            server.Shutdown(SocketShutdown.Send);

            var act = () => connecting;
            await act.Should().ThrowAsync<IOException>()
                .WithMessage("The server closed the connection during the rlogin handshake.");
        }
        session.State.Should().Be(SessionState.Faulted);
    }
}
