using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Protocols.Serial;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// When a connect from the connection tree offers to fix a vault that couldn't supply its credential, and tries
/// again (issue #490). That MCP never offers is covered in <see cref="McpBridgeServiceConnectionFailureTests"/>.
/// </summary>
public sealed class ConnectionTreeVaultPromptTests
{
    private const string LockedMessage = "Bitwarden vault is not unlocked.";

    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>A tree with one saved connection; each connect attempt does the next of <see cref="Attempts"/>, and each vault prompt answers with the next of <see cref="Answers"/>.</summary>
    private sealed class Harness
    {
        public ConnectionProfile Profile { get; } = new() { Id = Guid.NewGuid(), Name = "web", ProtocolId = "ssh" };
        public Mock<ISessionManager> Sessions { get; } = new();
        public ConnectionTreeViewModel Tree { get; }
        public ConnectionNodeViewModel Node { get; }
        public List<VaultUnavailableException> Prompts { get; } = [];
        public Queue<Func<Task<bool>>> Answers { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<Exception?> Attempts { get; } = new();
        public List<string> Errors { get; } = [];
        // Two connects at once run on different threads once a dialog closes (issue #521), so these are atomic.
        private int _connecting;
        private int _connectCalls;
        public int Connecting => Volatile.Read(ref _connecting);
        public int ConnectCalls => Volatile.Read(ref _connectCalls);

        /// <summary>
        /// Whether a prompt asserts that nothing is connecting. Off for a test with two connects: the first one's retry is
        /// connecting while the second's dialog is offered, and the count can't say which connect it is.
        /// </summary>
        public bool NothingConnectingAtPrompt { get; set; } = true;

        public Harness(bool withPrompt = true)
        {
            var registry = new Mock<IProtocolRegistry>();
            registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);
            Tree = new ConnectionTreeViewModel(Mock.Of<IProfileStore>(), Sessions.Object, registry.Object, new FakeComPortWatcher())
            {
                BeginConnecting = _ =>
                {
                    Interlocked.Increment(ref _connecting);
                    return new Token(() => Interlocked.Decrement(ref _connecting));
                },
            };
            if (withPrompt)
            {
                Tree.FixVault = problem =>
                {
                    if (NothingConnectingAtPrompt)
                        Connecting.Should().Be(0, "nothing is connecting while the dialog is up");
                    lock (Prompts)
                        Prompts.Add(problem);
                    return Answers.Dequeue()();
                };
            }
            Tree.ErrorOccurred += (_, message) => Errors.Add(message);
            Node = new ConnectionNodeViewModel(Profile, Tree);

            Sessions.Setup(s => s.OpenAsync(Profile.Id, It.IsAny<CancellationToken>())).Returns(() =>
            {
                Interlocked.Increment(ref _connectCalls);
                return Attempts.TryDequeue(out var failure) && failure is not null
                    ? Task.FromException<IProtocolSession>(failure)
                    : Task.FromResult(Mock.Of<IProtocolSession>());
            });
        }

        public void Answer(bool fixedIt) => Answers.Enqueue(() => Task.FromResult(fixedIt));

        public Task ConnectAsync() => Node.ConnectCommand.ExecuteAsync(null);

        private sealed class Token(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private static VaultUnavailableException Vault(VaultProblem problem, string message = LockedMessage) => new(problem, message);

    [Theory]
    [InlineData(VaultProblem.BitwardenLocked)]
    [InlineData(VaultProblem.BitwardenLoggedOut)]
    [InlineData(VaultProblem.KeePassNotPaired)]
    [InlineData(VaultProblem.KeePassPairingRejected)]
    [InlineData(VaultProblem.KeePassNotRunning)]
    [InlineData(VaultProblem.KeePassDatabaseLocked)]
    public async Task VaultProblem_IsOffered_AndTheConnectIsTriedAgain(VaultProblem problem)
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(problem));
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.Problem.Should().Be(problem);
        h.ConnectCalls.Should().Be(2);
        h.Errors.Should().BeEmpty();
        h.Connecting.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_FailsTheConnect_WithTheVaultsError_AsBefore()
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));
        h.Answer(fixedIt: false);

        await h.ConnectAsync();

        h.Errors.Should().Equal(LockedMessage);
        h.ConnectCalls.Should().Be(1, "nothing is tried after a cancel");
    }

    [Fact]
    public async Task SameProblemAgain_IsNotOfferedTwice_AndFailsTheConnect()
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle();
        h.ConnectCalls.Should().Be(2);
        h.Errors.Should().Equal(LockedMessage);
    }

    [Fact]
    public async Task ADifferentProblemOnTheRetry_IsOfferedToo()
    {
        // KeePass started, but its database is still locked.
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.KeePassNotRunning, "not running"));
        h.Attempts.Enqueue(Vault(VaultProblem.KeePassDatabaseLocked, "locked"));
        h.Answer(fixedIt: true);
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Select(p => p.Problem).Should().Equal(VaultProblem.KeePassNotRunning, VaultProblem.KeePassDatabaseLocked);
        h.ConnectCalls.Should().Be(3);
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAPrompt_TheVaultsErrorShows_AsBefore()
    {
        var h = new Harness(withPrompt: false);
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));

        await h.ConnectAsync();

        h.Errors.Should().Equal(LockedMessage);
        h.ConnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task OtherFailures_AreNotOffered()
    {
        var h = new Harness();
        h.Attempts.Enqueue(new InvalidOperationException("Bitwarden item 'x' not found."));

        await h.ConnectAsync();

        h.Prompts.Should().BeEmpty();
        h.Errors.Should().Equal("Bitwarden item 'x' not found.");
    }

    [Fact]
    public async Task ConnectsFailingTogether_AreOfferedOneAtATime()
    {
        // When the first dialog closes, the first connect retries on the test's thread while the second, let in by the
        // queue, offers its dialog on a pool thread. They overlap, so "nothing is connecting" can't hold (issue #521).
        var h = new Harness { NothingConnectingAtPrompt = false };
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));
        h.Attempts.Enqueue(Vault(VaultProblem.BitwardenLocked));
        var firstDialog = new TaskCompletionSource<bool>();
        h.Answers.Enqueue(() => firstDialog.Task);
        h.Answer(fixedIt: true); // The second prompt: the vault was unlocked by the first.

        // Both connects fail and reach the prompt synchronously: the fake fails at once and nothing else awaits.
        var first = h.ConnectAsync();
        var second = new ConnectionNodeViewModel(h.Profile, h.Tree).ConnectCommand.ExecuteAsync(null);

        h.Prompts.Should().ContainSingle("the second waits for the first dialog to close");
        firstDialog.SetResult(true);
        await Task.WhenAll(first, second);

        h.Prompts.Should().HaveCount(2);
        h.Errors.Should().BeEmpty();
    }
}
