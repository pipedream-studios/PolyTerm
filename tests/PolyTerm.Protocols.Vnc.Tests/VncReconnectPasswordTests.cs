using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// The server's password changes while the connection is down (issue #916). The session used to send the old one
/// every few seconds for good.
/// </summary>
public sealed class VncReconnectPasswordTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task APasswordUpdatedInTheVault_IsUsedToReconnect()
    {
        await using var run = await Run.StartAsync("old", _ => Saved("new"));

        run.DropAndRequire("new");
        await run.Reconnected.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        run.States.Should().Equal(SessionState.Reconnecting, SessionState.Connected);
        run.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)] // a login that was typed can't be looked up again
    [InlineData(true)]  // the vault still has the old password
    public async Task ARefusedPassword_EndsTheSession_AndStopsTrying(bool saved)
    {
        await using var run = await Run.StartAsync("old", saved ? _ => Saved("old") : null);

        run.DropAndRequire("new");
        await run.AssertEndedAsync(CredentialFailure.Rejected,
            "The connection was lost, and the server rejected the password when reconnecting.");
    }

    [Fact]
    public async Task APasswordWhereThereWasNone_EndsTheSession_AndStopsTrying()
    {
        await using var run = await Run.StartAsync(null, _ => Task.FromResult(new ReconnectCredentials()));

        run.DropAndRequire("new");
        await run.AssertEndedAsync(CredentialFailure.Missing, "The connection was lost, and the server now needs a password.");
        run.Server.ChallengeResponseReceived.Should().BeFalse("no empty password should be sent to the server");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an unlock the user turned down
    public async Task AVaultThatCannotBeRead_ReconnectsWithTheLastPassword(bool cancelled)
    {
        await using var run = await Run.StartAsync("old",
            _ => throw (cancelled ? new OperationCanceledException() : new InvalidOperationException("The vault is locked.")));

        run.DropAndRequire("old");
        await run.Reconnected.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        run.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ClosingWhileTheVaultIsAsked_DoesNotWaitForIt()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = await Run.StartAsync("old", _ =>
        {
            asked.TrySetResult();
            return new TaskCompletionSource<ReconnectCredentials>().Task; // never answers, and ignores cancellation
        });

        run.DropAndRequire("new");
        await asked.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await run.Session.DisconnectAsync(TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        run.States.Should().Equal(SessionState.Reconnecting, SessionState.Closing, SessionState.Closed);
        run.Errors.Should().BeEmpty();
    }

    private static Task<ReconnectCredentials> Saved(string password) =>
        Task.FromResult(new ReconnectCredentials { Credential = new CredentialMaterial { Secret = Encoding.UTF8.GetBytes(password) } });

    /// <summary>A session connected to a server that can drop it and then want another password.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly CancellationTokenSource _serverCts = new(TimeSpan.FromSeconds(60));
        private readonly TaskCompletionSource _drop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public required FakeRfbServer Server { get; init; }
        public required VncSession Session { get; init; }
        public ConcurrentQueue<SessionState> States { get; } = new();
        public ConcurrentQueue<Exception> Errors { get; } = new();
        public Task Reconnected => _reconnected.Task;

        public static async Task<Run> StartAsync(string? password, Func<CancellationToken, Task<ReconnectCredentials>>? refresh)
        {
            Run? run = null;
            var served = 0;
            var server = new FakeRfbServer(4, 4, (1, 2, 3))
            {
                RequiredPassword = password,
                Connections = 10,
                AfterUpdate = async (stream, _, ct) =>
                {
                    if (++served == 1)
                    {
                        await run!._drop.Task.WaitAsync(ct);
                        stream.Socket.Shutdown(SocketShutdown.Send);
                    }
                    await VncSessionCloseTests.DrainUntilClosedAsync(stream, ct);
                },
            };
            var session = new VncSession(
                new SessionContext
                {
                    SessionId = Guid.NewGuid(),
                    Profile = new ConnectionProfile { Name = "fake-vnc", ProtocolId = "vnc", Host = "127.0.0.1", Port = server.Port },
                    Credential = password is null ? null : new CredentialMaterial { Secret = Encoding.UTF8.GetBytes(password) },
                    HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
                    RefreshCredentialsAsync = refresh,
                },
                NullLoggerFactory.Instance) { ReconnectDelay = TimeSpan.FromMilliseconds(100) };
            run = new Run { Server = server, Session = session };
            server.Start(run._serverCts.Token);

            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.ErrorOccurred += (_, e) => run.Errors.Enqueue(e.Exception);
            session.StateChanged += (_, e) =>
            {
                run.States.Enqueue(e.Current);
                if (e.Current == SessionState.Connected) run._reconnected.TrySetResult();
                if (e.Current == SessionState.Faulted) run._faulted.TrySetResult();
            };
            return run;
        }

        public void DropAndRequire(string password)
        {
            Server.RequiredPassword = password;
            _drop.SetResult();
        }

        public async Task AssertEndedAsync(CredentialFailure failure, string message)
        {
            await _faulted.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            await Task.Delay(500, TestContext.Current.CancellationToken); // long enough for several more attempts

            States.Should().Equal(SessionState.Reconnecting, SessionState.Faulted);
            var error = Errors.Should().ContainSingle().Which.Should().BeOfType<CredentialFailureException>().Which;
            error.Failure.Should().Be(failure);
            error.Message.Should().Be(message);
            Server.Accepted.Should().Be(2, "one refusal is enough");
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync().AsTask().WaitAsync(Timeout);
            await _serverCts.CancelAsync();
            await Server.DisposeAsync();
            _serverCts.Dispose();
        }
    }
}
