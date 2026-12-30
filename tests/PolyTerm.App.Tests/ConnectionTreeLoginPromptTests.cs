using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Protocols.Serial;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// When a connect from the connection tree asks for a login and tries again (issue #412). That MCP never asks
/// is covered in <see cref="McpBridgeServiceConnectionFailureTests"/>.
/// </summary>
public sealed class ConnectionTreeLoginPromptTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>A tree with one saved connection, answering each login prompt with the next of <see cref="Answers"/>.</summary>
    private sealed class Harness
    {
        public ConnectionProfile Profile { get; } = new() { Id = Guid.NewGuid(), Name = "win", ProtocolId = "rdp" };
        public Mock<ISessionManager> Sessions { get; } = new();
        public ConnectionTreeViewModel Tree { get; }
        public ConnectionNodeViewModel Node { get; }
        public List<LoginPromptRequest> Prompts { get; } = [];
        public Queue<LoginPromptResult?> Answers { get; } = new();
        public List<string> Errors { get; } = [];
        public int Connecting { get; private set; }

        public Harness()
        {
            var registry = new Mock<IProtocolRegistry>();
            registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);
            Tree = new ConnectionTreeViewModel(Mock.Of<IProfileStore>(), Sessions.Object, registry.Object, new FakeComPortWatcher())
            {
                BeginConnecting = _ =>
                {
                    Connecting++;
                    return new Token(() => Connecting--);
                },
                AskForLogin = request =>
                {
                    Connecting.Should().Be(0, "nothing is connecting while the dialog is up");
                    Prompts.Add(request);
                    return Task.FromResult(Answers.Dequeue());
                },
            };
            Tree.ErrorOccurred += (_, message) => Errors.Add(message);
            Node = new ConnectionNodeViewModel(Profile, Tree);
        }

        public void FirstConnectThrows(Exception ex) =>
            Sessions.Setup(s => s.OpenAsync(Profile.Id, It.IsAny<CancellationToken>())).ThrowsAsync(ex);

        public void ConnectWith(TypedLogin login, Exception? failure = null)
        {
            var setup = Sessions.Setup(s => s.OpenWithLoginAsync(Profile.Id, login, It.IsAny<CancellationToken>()));
            if (failure is null) setup.ReturnsAsync(Mock.Of<IProtocolSession>());
            else setup.ThrowsAsync(failure);
        }

        public Task ConnectAsync() => Node.ConnectCommand.ExecuteAsync(null);

        public void VerifyTypedLoginAttempts(int expected) => Sessions.Verify(
            s => s.OpenWithLoginAsync(It.IsAny<Guid>(), It.IsAny<TypedLogin>(), It.IsAny<CancellationToken>()),
            Times.Exactly(expected));

        private sealed class Token(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private static TypedLogin Login(string username = "alice") =>
        new() { Username = username, Password = "not-a-real-password" };

    private static LoginPromptResult Answer(TypedLogin login) => new(login, Save: false);

    private static CredentialFailureException Failure(CredentialFailure failure, string? username = null, string? domain = null) =>
        new(failure) { Username = username, Domain = domain };

    [Theory]
    [InlineData(CredentialFailure.Missing)]
    [InlineData(CredentialFailure.Rejected)]
    public async Task MissingOrRejectedLogin_IsAskedFor_AndTheTypedOneConnects(CredentialFailure failure)
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(failure, "bob", "CORP"));
        var login = Login();
        h.Answers.Enqueue(Answer(login));
        h.ConnectWith(login);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.Should().Be(
            new LoginPromptRequest("win", new CredentialFailureException(failure).Message, "bob", "CORP"));
        h.VerifyTypedLoginAttempts(1);
        h.Errors.Should().BeEmpty();
        h.Connecting.Should().Be(0);
    }

    [Fact]
    public async Task RejectedAgain_AsksAgain_SayingItWasRejected_WithWhatWasTyped()
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(CredentialFailure.Missing));
        var wrong = Login("carol");
        var right = Login();
        h.Answers.Enqueue(Answer(wrong));
        h.Answers.Enqueue(Answer(right));
        h.ConnectWith(wrong, Failure(CredentialFailure.Rejected, "carol"));
        h.ConnectWith(right);

        await h.ConnectAsync();

        h.Prompts.Should().HaveCount(2);
        h.Prompts[1].Message.Should().Be("The server rejected the username or password.");
        h.Prompts[1].Username.Should().Be("carol");
        h.VerifyTypedLoginAttempts(2);
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_ShowsTheError_AndTriesNothingElse()
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(CredentialFailure.Missing));
        h.Answers.Enqueue(null);

        await h.ConnectAsync();

        h.Errors.Should().Equal("The server needs a username and password before it will connect.");
        h.VerifyTypedLoginAttempts(0);
    }

    [Fact]
    public async Task CancellingAfterARetry_ShowsTheLatestError()
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(CredentialFailure.Missing));
        var wrong = Login();
        h.Answers.Enqueue(Answer(wrong));
        h.Answers.Enqueue(null);
        h.ConnectWith(wrong, Failure(CredentialFailure.Rejected));

        await h.ConnectAsync();

        h.Errors.Should().Equal("The server rejected the username or password.");
        h.VerifyTypedLoginAttempts(1);
    }

    [Theory]
    [InlineData(CredentialFailure.PasswordExpired)]
    [InlineData(CredentialFailure.PasswordMustChange)]
    [InlineData(CredentialFailure.AccountDisabled)]
    [InlineData(CredentialFailure.AccountLockedOut)]
    [InlineData(CredentialFailure.AccountExpired)]
    public async Task AccountProblems_GoStraightToTheError(CredentialFailure failure)
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(failure));

        await h.ConnectAsync();

        h.Prompts.Should().BeEmpty();
        h.Errors.Should().Equal(new CredentialFailureException(failure).Message);
    }

    [Fact]
    public async Task AnyOtherFailure_GoesStraightToTheError()
    {
        var h = new Harness();
        h.FirstConnectThrows(new InvalidOperationException("No route to host"));

        await h.ConnectAsync();

        h.Prompts.Should().BeEmpty();
        h.Errors.Should().Equal("No route to host");
    }

    [Fact]
    public async Task ARetryThatFailsForAnotherReason_StopsAsking()
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(CredentialFailure.Rejected));
        var login = Login();
        h.Answers.Enqueue(Answer(login));
        h.ConnectWith(login, new TimeoutException("Didn't finish"));

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle();
        h.Errors.Should().Equal("Didn't finish");
        h.Connecting.Should().Be(0);
    }

    [Fact]
    public async Task WithNoPromptSet_TheErrorIsShownAsBefore()
    {
        var h = new Harness();
        h.Tree.AskForLogin = null;
        h.FirstConnectThrows(Failure(CredentialFailure.Rejected));

        await h.ConnectAsync();

        h.Errors.Should().Equal("The server rejected the username or password.");
        h.VerifyTypedLoginAttempts(0);
    }

    [Fact]
    public async Task ConnectionsFailingTogether_AreAskedAboutOneAtATime()
    {
        var h = new Harness();
        h.FirstConnectThrows(Failure(CredentialFailure.Missing));
        var dialogs = new List<TaskCompletionSource<LoginPromptResult?>>();
        h.Tree.AskForLogin = _ =>
        {
            var dialog = new TaskCompletionSource<LoginPromptResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (dialogs) dialogs.Add(dialog);
            return dialog.Task;
        };
        int Shown() { lock (dialogs) return dialogs.Count; }

        var first = h.ConnectAsync();
        var second = new ConnectionNodeViewModel(h.Profile, h.Tree).ConnectCommand.ExecuteAsync(null);

        Shown().Should().Be(1, "the second waits for the first dialog to close");
        dialogs[0].SetResult(null);
        await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        SpinWait.SpinUntil(() => Shown() == 2, TimeSpan.FromSeconds(10)).Should().BeTrue();

        dialogs[1].SetResult(null);
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private const string KeyPath = "/keys/id";

    /// <summary>Issue #858: a wrong passphrase, the right one, then the account's password, with each kept for the next try.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedKey_AsksForItsPassphrase_AndKeepsItWhenALoginIsAskedForToo(bool saved)
    {
        var h = new Harness();
        h.Tree.AskForLogin = request =>
        {
            h.Prompts.Add(request);
            return Task.FromResult<LoginPromptResult?>(Answer(Login()));
        };
        var asked = new List<KeyPassphraseRequest>();
        var typed = new Queue<string>(["wrong", "right"]);
        h.Tree.AskForKeyPassphrase = request =>
        {
            h.Connecting.Should().Be(0, "nothing is connecting while the dialog is up");
            asked.Add(request);
            return Task.FromResult<KeyPassphraseAnswer?>(new KeyPassphraseAnswer(typed.Dequeue()));
        };
        var tried = new List<string>();
        Task<IProtocolSession> Open(TypedKeyPassphrases passphrases, TypedLogin? login)
        {
            passphrases.TryGet(KeyPath, out var passphrase).Should().BeTrue();
            tried.Add($"{passphrase} {login?.Username}".Trim());
            return tried.Count switch
            {
                1 => Task.FromException<IProtocolSession>(new KeyPassphraseNeededException(KeyPath, "Wrong.")),
                2 => Task.FromException<IProtocolSession>(Failure(CredentialFailure.Missing)),
                _ => Task.FromResult(Mock.Of<IProtocolSession>()),
            };
        }
        var needed = new KeyPassphraseNeededException(KeyPath, "Locked.");
        h.FirstConnectThrows(needed);
        h.Sessions.Setup(s => s.OpenDirectAsync(h.Profile, It.IsAny<CancellationToken>())).ThrowsAsync(needed);
        h.Sessions.Setup(s => s.OpenWithKeyPassphrasesAsync(h.Profile.Id, It.IsAny<TypedKeyPassphrases>(), It.IsAny<TypedLogin?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, TypedKeyPassphrases p, TypedLogin? l, CancellationToken _) => Open(p, l));
        h.Sessions.Setup(s => s.OpenDirectWithKeyPassphrasesAsync(h.Profile, It.IsAny<TypedKeyPassphrases>(), It.IsAny<TypedLogin?>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionProfile _, TypedKeyPassphrases p, TypedLogin? l, CancellationToken _) => Open(p, l));

        await (saved ? h.ConnectAsync() : h.Tree.ConnectDirectAsync(h.Profile));

        asked.Should().Equal(new KeyPassphraseRequest("win", "Locked."), new KeyPassphraseRequest("win", "Wrong."));
        tried.Should().Equal("wrong", "right", "right alice");
        h.Prompts.Should().ContainSingle();
        h.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedKey_CancelledOrWithNoPrompt_SaysWhatToDo(bool canAsk)
    {
        var h = new Harness();
        if (canAsk) h.Tree.AskForKeyPassphrase = _ => Task.FromResult<KeyPassphraseAnswer?>(null);
        h.FirstConnectThrows(new KeyPassphraseNeededException(KeyPath, "Locked."));

        await h.ConnectAsync();

        h.Prompts.Should().BeEmpty("a passphrase isn't a login");
        h.Errors.Should().ContainSingle().Which.Should().StartWith("Locked. Load the key in your SSH agent");
    }

    [Fact]
    public async Task DirectConnect_MissingOrRejectedLogin_AsksWithoutSave_AndRetriesDirect()
    {
        var h = new Harness();
        var quick = new ConnectionProfile { Name = "192.0.2.11", ProtocolId = "rdp", Host = "192.0.2.11", Port = 3389 };
        h.Sessions.Setup(s => s.OpenDirectAsync(quick, It.IsAny<CancellationToken>()))
            .ThrowsAsync(Failure(CredentialFailure.Missing));
        var login = Login();
        h.Answers.Enqueue(Answer(login));
        h.Sessions.Setup(s => s.OpenDirectWithLoginAsync(quick, login, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IProtocolSession>());

        await h.Tree.ConnectDirectAsync(quick);

        h.Prompts.Should().ContainSingle().Which.Should().Be(
            new LoginPromptRequest("192.0.2.11", new CredentialFailureException(CredentialFailure.Missing).Message,
                null, null, CanSave: false, Save: false, PasswordOnly: false, ShowDomain: true));
        h.Sessions.Verify(s => s.OpenDirectWithLoginAsync(quick, login, It.IsAny<CancellationToken>()), Times.Once);
        h.Connecting.Should().Be(0);
    }

    [Fact]
    public async Task DirectConnect_VncPasswordOnly_AndSshWithoutDomain_PassTheirFlagsToTheDialog()
    {
        var h = new Harness();
        var vnc = new ConnectionProfile { Name = "vnc-box:5901", ProtocolId = "vnc", Host = "vnc-box", Port = 5901 };
        h.Sessions.Setup(s => s.OpenDirectAsync(vnc, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CredentialFailureException(CredentialFailure.Missing, passwordOnly: true));
        var vncLogin = new TypedLogin { Username = "", Password = "not-a-real-password" };
        h.Answers.Enqueue(Answer(vncLogin));
        h.Sessions.Setup(s => s.OpenDirectWithLoginAsync(vnc, vncLogin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IProtocolSession>());

        await h.Tree.ConnectDirectAsync(vnc);

        var ssh = new ConnectionProfile { Name = "alice@ssh-box", ProtocolId = "ssh", Host = "ssh-box", Port = 22 };
        h.Sessions.Setup(s => s.OpenDirectAsync(ssh, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CredentialFailureException(CredentialFailure.Missing) { Username = "alice", SupportsDomain = false });
        var sshLogin = Login("alice");
        h.Answers.Enqueue(Answer(sshLogin));
        h.Sessions.Setup(s => s.OpenDirectWithLoginAsync(ssh, sshLogin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IProtocolSession>());

        await h.Tree.ConnectDirectAsync(ssh);

        h.Prompts.Should().HaveCount(2);
        h.Prompts[0].PasswordOnly.Should().BeTrue();
        h.Prompts[0].ShowDomain.Should().BeFalse();
        h.Prompts[0].CanSave.Should().BeFalse();
        h.Prompts[1].PasswordOnly.Should().BeFalse();
        h.Prompts[1].ShowDomain.Should().BeFalse();
        h.Prompts[1].Username.Should().Be("alice");
        h.Prompts[1].CanSave.Should().BeFalse();
    }
}
