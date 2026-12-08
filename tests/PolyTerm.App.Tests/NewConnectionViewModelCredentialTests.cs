using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the credential-vault "Browse…" picker on <see cref="NewConnectionViewModel"/> — issue #73's
/// remaining scope item after the GUI on-switch (issue #73's first fix) and the KeePass/Bitwarden
/// unlock flow (issue #78) landed: a way to actually pick an existing vault entry for a connection
/// instead of typing a password by hand.
/// </summary>
public sealed class NewConnectionViewModelCredentialTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private static (NewConnectionViewModel Vm, Mock<IProfileStore> Store) MakeViewModel(
        IReadOnlyList<ICredentialProvider>? providers = null, ConnectionProfile? existing = null, ICredentialWriter? credWriter = null,
        IReadOnlyList<string>? extraProtocolIds = null)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        var sessions = new Mock<ISessionManager>();

        string? reason = null;
        var sshDescriptor = new Mock<IProtocolDescriptor>();
        sshDescriptor.Setup(d => d.Id).Returns("ssh");
        sshDescriptor.Setup(d => d.DisplayName).Returns("SSH");
        sshDescriptor.Setup(d => d.DefaultPort).Returns(22);
        sshDescriptor.Setup(d => d.IsAvailable(out reason)).Returns(true);

        var descriptors = new List<IProtocolDescriptor> { sshDescriptor.Object };
        foreach (var id in extraProtocolIds ?? [])
        {
            var d = new Mock<IProtocolDescriptor>();
            d.Setup(x => x.Id).Returns(id);
            d.Setup(x => x.DisplayName).Returns(id.ToUpperInvariant());
            d.Setup(x => x.DefaultPort).Returns(1);
            d.Setup(x => x.IsAvailable(out reason)).Returns(true);
            descriptors.Add(d.Object);
        }

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns(descriptors);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());

        var vm = new NewConnectionViewModel(store.Object, tree, registry.Object, existing, credWriter,
            credentialProviders: providers ?? []);
        return (vm, store);
    }

    [AvaloniaFact]
    public void HasCredentialProviders_ReflectsWhetherAnyWerePassedIn()
    {
        MakeViewModel().Vm.HasCredentialProviders.Should().BeFalse("no providers were passed in");

        var provider = new Mock<ICredentialProvider>();
        MakeViewModel([provider.Object]).Vm.HasCredentialProviders.Should().BeTrue();
    }

    [AvaloniaTheory]
    [InlineData("ssh", true)]
    [InlineData("rdp", true)]
    [InlineData("vnc", true)]
    [InlineData("telnet", false)]
    [InlineData("rlogin", false)]
    [InlineData("http", false)]
    [InlineData("https", false)]
    [InlineData("serial", false)]
    public void ShowCredentialWarning_OnlyAppearsForProtocolsThatAuthenticateWithTheStoredCredential(string protocolId, bool expected)
    {
        var (vm, _) = MakeViewModel(extraProtocolIds: ["rdp", "vnc", "telnet", "rlogin", "http", "https", "serial"]);

        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == protocolId);

        vm.ShowCredentialWarning.Should().Be(expected, "issue #271 - nothing entered, protocol {0}", protocolId);
    }

    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    public void CredentialWarningText_ForRdpAndVnc_DoesNotMentionSshKeysOrAgents(string protocolId)
    {
        var (vm, _) = MakeViewModel(extraProtocolIds: ["rdp", "vnc"]);
        vm.CredentialWarningText.Should().Contain("ask for a login", "SSH prompts at connect time when no credential is set");

        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == protocolId);

        vm.CredentialWarningText.Should().NotContain("SSH").And.NotContain("key path");
        vm.CredentialWarningText.Should().Contain("ask for one when connecting");
    }

    [AvaloniaFact]
    public async Task BrowseCredentialCommand_OnSelection_SetsLabelAndSuppressesTheCredentialWarning()
    {
        var (vm, _) = MakeViewModel();
        vm.ShowCredentialWarning.Should().BeTrue("nothing's been entered yet");

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-1", DisplayName = "prod-server", Username = "root" },
                "Bitwarden"));

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: prod-server (root)");
        vm.ShowCredentialWarning.Should().BeFalse("a credential was picked from the vault");
        vm.Username.Should().BeEmpty("issue #347 - a copied username would override the credential, even after picking another one");
        vm.UsernamePlaceholder.Should().Be("root (from the credential)");
    }

    private static CredentialPickResult PasswordPick(string itemRef, string? username) => new(
        new CredentialSummary { ProviderId = "bitwarden", ItemRef = itemRef, DisplayName = itemRef, Username = username },
        "Bitwarden");

    [AvaloniaFact]
    public async Task UsernamePlaceholder_FollowsWhicheverCredentialIsBound()
    {
        var (vm, store) = MakeViewModel();
        vm.Name = "prod";
        vm.Host = "prod.example.com";
        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));
        vm.UsernamePlaceholder.Should().BeNull("nothing is bound");

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(PasswordPick("a", "alice"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(PasswordPick("b", "bob"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.UsernamePlaceholder.Should().Be("bob (from the credential)");

        await vm.SaveCommand.ExecuteAsync(null);
        saved!.Settings.Should().NotContainKey("username", "so the credential's username is the one used");

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(PasswordPick("c", null));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        vm.UsernamePlaceholder.Should().BeNull("a password-only entry has no username to offer");

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(PasswordPick("a", "alice"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        vm.ClearCredentialCommand.Execute(null);
        vm.UsernamePlaceholder.Should().BeNull("the binding was removed");
    }

    [AvaloniaTheory]
    [InlineData("ssh", true)]
    [InlineData("rdp", true)]
    [InlineData("rlogin", true)]
    [InlineData("telnet", false)]
    [InlineData("vnc", false)]
    public async Task UsernamePlaceholder_OnlyAppearsForProtocolsThatSignInWithTheCredentialsUsername(string protocolId, bool expected)
    {
        var (vm, _) = MakeViewModel(extraProtocolIds: ["rdp", "rlogin", "telnet", "vnc"]);
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(PasswordPick("a", "alice"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == protocolId);

        (vm.UsernamePlaceholder is not null).Should().Be(expected);
    }

    [AvaloniaFact]
    public async Task UsernamePlaceholder_ForAnExistingCredential_HidesOnceATypedPasswordWouldReplaceIt()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)[PasswordPick("item-42", "root").Summary]);

        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference("bitwarden", "item-42"),
        };

        var (vm, _) = MakeViewModel([provider.Object], existing);
        await Task.Delay(50); // let the constructor's fire-and-forget resolution complete

        vm.UsernamePlaceholder.Should().Be("root (from the credential)");

        vm.Password = "new-password";
        vm.UsernamePlaceholder.Should().BeNull("saving writes a new keychain credential from the form's fields");

        vm.Password = "";
        vm.UsernamePlaceholder.Should().Be("root (from the credential)");
    }

    private static CredentialPickResult SshKeyPick() => new(
        new CredentialSummary
        {
            ProviderId = "bitwarden", ItemRef = "key-1", DisplayName = "deploy key",
            Kind = CredentialKind.SshKey, KeyFingerprint = "SHA256:abc",
        },
        "Bitwarden");

    /// <summary>Issue #283: a bound SSH key is labelled as one, satisfies the SSH "no password or key" check, and doesn't touch Username.</summary>
    [AvaloniaFact]
    public async Task BrowseCredentialCommand_PickingAnSshKey_LabelsItAsAKey_AndSuppressesTheWarning()
    {
        var (vm, _) = MakeViewModel();
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(SshKeyPick());

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: deploy key (SSH key)");
        vm.SelectedCredentialKind.Should().Be(CredentialKind.SshKey);
        vm.ShowCredentialWarning.Should().BeFalse("an SSH key is a usable SSH credential");
        vm.Username.Should().BeEmpty();
        vm.UsernamePlaceholder.Should().BeNull("a key entry has no username, and its fingerprint isn't one");
    }

    /// <summary>Issue #283: the picker hides keys for non-SSH protocols, but switching protocol after picking one must still warn.</summary>
    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    [InlineData("telnet")]
    public async Task SwitchingAwayFromSsh_WithAnSshKeyBound_WarnsThatOnlySshCanUseIt(string protocolId)
    {
        var (vm, _) = MakeViewModel(extraProtocolIds: [protocolId]);
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(SshKeyPick());
        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == protocolId);

        vm.ShowCredentialWarning.Should().BeTrue();
        vm.CredentialWarningText.Should().Contain("only SSH connections can use");

        vm.ClearCredentialCommand.Execute(null);
        vm.CredentialWarningText.Should().NotContain("only SSH connections can use");
    }

    [AvaloniaFact]
    public async Task OpeningExistingProfile_BoundToAnSshKey_LabelsItAsAKey()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)[SshKeyPick().Summary]);

        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference("bitwarden", "key-1"),
        };

        var (vm, _) = MakeViewModel([provider.Object], existing);
        await Task.Delay(50); // let the constructor's fire-and-forget resolution complete

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: deploy key (SSH key)");
        vm.SelectedCredentialKind.Should().Be(CredentialKind.SshKey);
    }

    /// <summary>Issue #485: a binding to an item in the vault's trash is named, and marked as trashed, so it can be told apart from a live item of the same name.</summary>
    [AvaloniaFact]
    public async Task OpeningExistingProfile_BoundToATrashedItem_MarksItInTheLabel()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)
            [
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "old", DisplayName = "deploy key", InTrash = true },
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "new", DisplayName = "deploy key", Kind = CredentialKind.SshKey },
            ]);

        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference("bitwarden", "old"),
        };

        var (vm, _) = MakeViewModel([provider.Object], existing);
        await Task.Delay(50); // let the constructor's fire-and-forget resolution complete

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: deploy key (in trash)");
    }

    [AvaloniaFact]
    public async Task BrowseCredentialCommand_LeavesATypedUsernameAlone()
    {
        var (vm, _) = MakeViewModel();
        vm.Username = "already-typed";

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-1", DisplayName = "prod-server", Username = "root" },
                "Bitwarden"));

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.Username.Should().Be("already-typed");
    }

    [AvaloniaFact]
    public async Task BrowseCredentialCommand_Cancelled_LeavesStateUnchanged()
    {
        var (vm, _) = MakeViewModel();
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(null);

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedCredentialLabel.Should().BeNull();
        vm.ShowCredentialWarning.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task ClearCredentialCommand_RevertsAPickedSelection()
    {
        var (vm, _) = MakeViewModel();
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "keepass", ItemRef = "uuid-1", DisplayName = "entry" }, "KeePass (KeePassRPC)"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        vm.ShowCredentialWarning.Should().BeFalse();

        vm.ClearCredentialCommand.Execute(null);

        vm.SelectedCredentialLabel.Should().BeNull();
        vm.ShowCredentialWarning.Should().BeTrue("clearing the pick should bring the warning back with nothing else entered");
    }

    [AvaloniaFact]
    public async Task SaveAsync_WithAPickedCredential_StoresItsReferenceOnTheProfile_AndNeverCallsTheCredentialWriter()
    {
        var (vm, store) = MakeViewModel();
        vm.Name = "prod";
        vm.Host = "prod.example.com";
        vm.Password = "some-password-that-should-be-ignored";

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-42", DisplayName = "prod-server", Username = "root" },
                "Bitwarden"));
        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        await vm.SaveCommand.ExecuteAsync(null);

        saved.Should().NotBeNull();
        saved!.Credential.Should().Be(new CredentialReference("bitwarden", "item-42"),
            "a credential picked via Browse should be stored directly, bypassing ICredentialWriter entirely");
    }

    [AvaloniaFact]
    public async Task OpeningExistingProfile_WithAVaultBoundCredential_ResolvesTheLabelOnLoad()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)[new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-42", DisplayName = "prod-server", Username = "root" }]);

        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference("bitwarden", "item-42"),
        };

        var (vm, _) = MakeViewModel([provider.Object], existing);
        await Task.Delay(50); // let the constructor's fire-and-forget resolution complete

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: prod-server (root)",
            "issue #82 - reopening Edit Connection should show which vault entry the saved credential is bound to, not leave the label blank");
        vm.ShowCredentialWarning.Should().BeFalse();
    }

    /// <summary>
    /// Issue #405: the keychain can't be listed, so its label and username come from the reference. The real
    /// provider is safe here: describing a reference doesn't touch the keychain.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("PolyTerm/abc|alice", "OS Keychain: saved password (alice)", "alice (from the credential)")]
    [InlineData(@"PolyTerm/abc|CORP\al|ice", @"OS Keychain: saved password (CORP\al|ice)", @"CORP\al|ice (from the credential)")]
    [InlineData("PolyTerm/abc|", "OS Keychain: saved password", null)]
    [InlineData("PolyTerm/abc", "OS Keychain: saved password", null)]
    public async Task OpeningExistingProfile_WithAKeychainCredential_TakesTheLabelAndUsernameFromTheReference(
        string itemRef, string label, string? placeholder)
    {
        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference(OsKeychainProvider.Id, itemRef),
        };

        var (vm, _) = MakeViewModel([provider], existing);
        await Task.Delay(50);

        vm.SelectedCredentialLabel.Should().Be(label);
        vm.UsernamePlaceholder.Should().Be(placeholder);
        vm.SelectedCredentialKind.Should().Be(CredentialKind.Password);
        vm.ShowCredentialWarning.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task OpeningExistingProfile_WhenProviderIsNoLongerRegistered_FallsBackToAVisibleLabelInsteadOfBlank()
    {
        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh",
            Credential = new CredentialReference("bitwarden", "item-42"),
        };

        // No providers passed in at all - simulates Bitwarden support having been disabled/removed
        // since the profile was originally saved.
        var (vm, _) = MakeViewModel(providers: [], existing: existing);
        await Task.Delay(50);

        vm.SelectedCredentialLabel.Should().NotBeNullOrEmpty(
            "a reference still exists on the profile even if it can't be resolved - the label (and Clear button) should still appear so the binding is visible and removable");
    }

    [AvaloniaFact]
    public async Task ClearCredentialCommand_OnAnExistingVaultBoundCredential_DetachesItOnSave()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)[new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-42", DisplayName = "prod-server", Username = "root" }]);

        var existing = new ConnectionProfile
        {
            Name = "prod", ProtocolId = "ssh", Host = "prod.example.com",
            Credential = new CredentialReference("bitwarden", "item-42"),
        };

        var (vm, store) = MakeViewModel([provider.Object], existing);
        await Task.Delay(50);
        vm.SelectedCredentialLabel.Should().NotBeNull("precondition: the existing credential resolved");

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.ClearCredentialCommand.Execute(null);

        vm.SelectedCredentialLabel.Should().BeNull();
        vm.ShowCredentialWarning.Should().BeTrue("issue #82 - clearing the existing binding with nothing else entered should bring the warning back");

        await vm.SaveCommand.ExecuteAsync(null);

        saved.Should().NotBeNull();
        saved!.Credential.Should().BeNull(
            "issue #82 - clearing an existing vault-bound credential should actually detach it on save, not silently fall back to keeping it");
    }

    [AvaloniaFact]
    public async Task SaveAsync_WhenTheKeychainWriteFails_ShowsTheErrorAndDoesNotSaveOrClose()
    {
        var writer = new Mock<ICredentialWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("user denied keychain access"));
        var (vm, store) = MakeViewModel(credWriter: writer.Object);
        vm.Name = "prod";
        vm.Host = "prod.example.com";
        vm.Username = "root";
        vm.Password = "hunter2";
        var closed = false;
        vm.RequestClose += (_, _) => closed = true;

        await vm.SaveCommand.ExecuteAsync(null);

        vm.SaveError.Should().Contain("user denied keychain access");
        vm.Saved.Should().BeFalse();
        closed.Should().BeFalse("the dialog should stay open so the user can retry or pick another credential");
        store.Verify(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()), Times.Never,
            "a profile whose password never made it into the keychain shouldn't be saved as if it had");
    }
}
