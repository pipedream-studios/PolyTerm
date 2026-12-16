using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers issue #617: the OS keychain entry behind a saved password goes when the password is cleared, replaced
/// by a vault entry, inherited over, or deleted with its profile, but never while another profile shares it and
/// never for an entry from a vault or one that isn't a profile's own.
/// </summary>
public sealed class OsKeychainCleanupTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>A store and a writer that can be asked what was deleted; the store holds exactly the profiles in <see cref="Profiles"/>.</summary>
    private sealed class Rig
    {
        public List<ConnectionProfile> Profiles { get; } = [];
        public Mock<IProfileStore> Store { get; } = new();
        public Mock<ICredentialWriter> Writer { get; } = new();
        public ConnectionTreeViewModel Tree { get; }
        public IProtocolRegistry Registry { get; }

        public Rig()
        {
            Store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Profiles.ToList());
            Store.Setup(s => s.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid id, CancellationToken _) => Profiles.FirstOrDefault(p => p.Id == id));
            Store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
                .Returns<ConnectionProfile, CancellationToken>((p, _) =>
                {
                    if (Profiles.All(x => x.Id != p.Id)) Profiles.Add(p);
                    return Task.FromResult(p);
                });
            Store.Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, CancellationToken>((id, _) =>
                {
                    Profiles.RemoveAll(p => p.Id == id);
                    return Task.CompletedTask;
                });

            string? reason = null;
            var ssh = new Mock<IProtocolDescriptor>();
            ssh.Setup(d => d.Id).Returns("ssh");
            ssh.Setup(d => d.DisplayName).Returns("SSH");
            ssh.Setup(d => d.DefaultPort).Returns(22);
            ssh.Setup(d => d.IsAvailable(out reason)).Returns(true);
            var registry = new Mock<IProtocolRegistry>();
            registry.Setup(r => r.All).Returns([ssh.Object]);
            registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);
            Registry = registry.Object;

            Tree = new ConnectionTreeViewModel(Store.Object, Mock.Of<ISessionManager>(), Registry, new FakeComPortWatcher(), Writer.Object);
        }

        public ConnectionProfile Add(ConnectionProfile profile)
        {
            Profiles.Add(profile);
            return profile;
        }

        public void VerifyDeleted(string key) =>
            Writer.Verify(w => w.DeleteAsync(key, It.IsAny<CancellationToken>()), Times.Once);

        public void VerifyNothingDeleted() =>
            Writer.Verify(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static CredentialReference Keychain(ConnectionProfile owner, string username = "ops") =>
        new(OsKeychainProvider.Id, $"PolyTerm/{owner.Id}|{username}");

    private static string KeyOf(ConnectionProfile owner) => $"PolyTerm/{owner.Id}";

    private static ConnectionProfile Connection(string name, Guid? parent = null) =>
        new() { Name = name, ProtocolId = "ssh", Host = "h.example.com", ParentId = parent };

    private static ConnectionProfile Folder(string name, Guid? parent = null) =>
        new() { Name = name, ProtocolId = "", IsFolder = true, ParentId = parent };

    private static CredentialPickResult VaultPick() =>
        new(new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-42", DisplayName = "prod", Username = "root" }, "Bitwarden");

    private static async Task DrainAsync()
    {
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
    }

    // --- Which references count as a profile's own password ---

    [Fact]
    public void OwnedKey_IsTheKeyOfAProfilesOwnKeychainEntry()
    {
        var id = Guid.NewGuid();

        OsKeychainCleanup.OwnedKey(new CredentialReference(OsKeychainProvider.Id, $"PolyTerm/{id}|ops"))
            .Should().Be($"PolyTerm/{id}");
        OsKeychainCleanup.OwnedKey(new CredentialReference(OsKeychainProvider.Id, $"PolyTerm/{id}"))
            .Should().Be($"PolyTerm/{id}", "an entry written with no username has no separator");
    }

    [Theory]
    [InlineData("bitwarden", "PolyTerm/0b0a9d3e-6c60-4e55-a5f5-0f1f4d3b2c11|ops")]            // another provider's entry, whatever it looks like
    [InlineData("os-keychain", "PolyTerm/Bitwarden/https://vault.example.com/me@example.com")] // PolyTerm's own, but not a profile's
    [InlineData("os-keychain", "PolyTerm/folder-1|ops")]
    [InlineData("os-keychain", "Other/0b0a9d3e-6c60-4e55-a5f5-0f1f4d3b2c11|ops")]
    [InlineData("os-keychain", "0b0a9d3e-6c60-4e55-a5f5-0f1f4d3b2c11|ops")]
    [InlineData("os-keychain", "")]
    public void OwnedKey_IsNullForAnythingElse(string providerId, string itemRef) =>
        OsKeychainCleanup.OwnedKey(new CredentialReference(providerId, itemRef)).Should().BeNull();

    [Fact]
    public void OwnedKey_IsNullForNoCredential() =>
        OsKeychainCleanup.OwnedKey(null).Should().BeNull();

    // --- The helper on its own ---

    [Fact]
    public async Task Release_DeletesAnEntryNothingStillUses()
    {
        var rig = new Rig();
        var gone = Connection("gone");

        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, Keychain(gone));

        rig.VerifyDeleted(KeyOf(gone));
    }

    [Fact]
    public async Task Release_KeepsAnEntryAnotherProfileStillRefersTo()
    {
        var rig = new Rig();
        var original = Connection("original");
        var copy = rig.Add(Connection("original (copy)"));
        copy.Credential = Keychain(original);

        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, Keychain(original));

        rig.VerifyNothingDeleted();
    }

    [Fact]
    public async Task Release_NeverDeletesAVaultEntryOrAnotherKindOfKeychainEntry()
    {
        var rig = new Rig();

        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, new CredentialReference("bitwarden", "item-42"));
        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, new CredentialReference("keepass", $"PolyTerm/{Guid.NewGuid()}"));
        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object,
            new CredentialReference(OsKeychainProvider.Id, "PolyTerm/Bitwarden/https://vault.example.com/me@example.com"));
        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, null);

        rig.VerifyNothingDeleted();
    }

    [Fact]
    public async Task Release_WithNoWriter_DoesNothing()
    {
        var rig = new Rig();

        var act = () => OsKeychainCleanup.ReleaseAsync(null, rig.Store.Object, Keychain(Connection("gone")));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Release_WhenTheKeychainFails_LogsAWarningInsteadOfThrowing()
    {
        var rig = new Rig();
        rig.Writer.Setup(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("keychain is locked"));
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var gone = Connection("gone");

        var act = () => OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, Keychain(gone), logger.Object);

        await act.Should().NotThrowAsync();
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.Is<Exception?>(e => e != null && e.Message == "keychain is locked"),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task Release_WhenTheStoreCantBeRead_KeepsTheEntry()
    {
        var rig = new Rig();
        rig.Store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("database is locked"));
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        await OsKeychainCleanup.ReleaseAsync(rig.Writer.Object, rig.Store.Object, Keychain(Connection("gone")), logger.Object);

        rig.VerifyNothingDeleted();
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    // --- Edit Connection ---

    private static NewConnectionViewModel EditConnection(Rig rig, ConnectionProfile existing) =>
        new(rig.Store.Object, rig.Tree, rig.Registry, existing, rig.Writer.Object, credentialProviders: []);

    [AvaloniaFact]
    public async Task EditConnection_ClearingTheSavedPassword_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().BeNull();
        rig.VerifyDeleted(KeyOf(conn));
    }

    [AvaloniaFact]
    public async Task EditConnection_ReplacingTheSavedPasswordWithAVaultEntry_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(VaultPick());
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().Be(new CredentialReference("bitwarden", "item-42"));
        rig.VerifyDeleted(KeyOf(conn));
    }

    [AvaloniaFact]
    public async Task EditConnection_InheritingTheCredentialFromAFolder_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = new CredentialReference("bitwarden", "shared");
        var conn = rig.Add(Connection("prod", folder.Id));
        conn.Credential = Keychain(conn);
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.InheritCredential = true;
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().BeNull();
        conn.Inherit.Should().HaveFlag(InheritanceMask.Credential);
        rig.VerifyDeleted(KeyOf(conn));
    }

    [AvaloniaFact]
    public async Task EditConnection_TypingANewPassword_ReplacesTheEntryInPlaceAndDoesNotDeleteIt()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        rig.Writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, string user, string _, CancellationToken _) => new CredentialReference(OsKeychainProvider.Id, $"{key}|{user}"));
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.Username = "ops";
        vm.Password = "new-secret";
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().Be(Keychain(conn));
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task EditConnection_KeepingTheSavedPassword_DeletesNothing()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.Name = "prod (renamed)";
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().Be(Keychain(conn));
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task EditConnection_ClearingACopysSharedPassword_KeepsTheOriginalsEntry()
    {
        var rig = new Rig();
        var original = rig.Add(Connection("prod"));
        original.Credential = Keychain(original);
        var copy = rig.Add(Connection("prod (copy)"));
        copy.Credential = original.Credential;
        var vm = EditConnection(rig, copy);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);

        copy.Credential.Should().BeNull();
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task EditConnection_ClearingAVaultCredential_DeletesNothing()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = new CredentialReference("bitwarden", "item-42");
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);

        conn.Credential.Should().BeNull();
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task EditConnection_WhenTheKeychainCantDelete_StillSaves()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        rig.Writer.Setup(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("keychain is locked"));
        var vm = EditConnection(rig, conn);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        conn.Credential.Should().BeNull("the save has to go through however the keychain answers");
        vm.Saved.Should().BeTrue();
        vm.SaveError.Should().BeNullOrEmpty();
    }

    // --- Edit Folder ---

    private static EditFolderViewModel EditFolder(Rig rig, ConnectionProfile folder) =>
        new(rig.Store.Object, folder, rig.Tree, rig.Writer.Object, []);

    [AvaloniaFact]
    public async Task EditFolder_ClearingTheSavedPassword_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = Keychain(folder);
        var vm = EditFolder(rig, folder);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);

        folder.Credential.Should().BeNull();
        rig.VerifyDeleted(KeyOf(folder));
    }

    [AvaloniaFact]
    public async Task EditFolder_ReplacingTheSavedPasswordWithAVaultEntry_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = Keychain(folder);
        var vm = EditFolder(rig, folder);
        await DrainAsync();

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(VaultPick());
        await vm.BrowseCredentialCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);

        folder.Credential.Should().Be(new CredentialReference("bitwarden", "item-42"));
        rig.VerifyDeleted(KeyOf(folder));
    }

    [AvaloniaFact]
    public async Task EditFolder_TypingANewPassword_DoesNotDeleteTheEntryItReplaced()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = Keychain(folder);
        rig.Writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, string user, string _, CancellationToken _) => new CredentialReference(OsKeychainProvider.Id, $"{key}|{user}"));
        var vm = EditFolder(rig, folder);
        await DrainAsync();

        vm.Username = "ops";
        vm.Password = "new-secret";
        await vm.SaveCommand.ExecuteAsync(null);

        folder.Credential.Should().Be(Keychain(folder));
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task EditFolder_ClearingAPasswordAnotherProfileShares_KeepsTheEntry()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = Keychain(folder);
        var other = rig.Add(Connection("pinned to the folder's entry"));
        other.Credential = folder.Credential;
        var vm = EditFolder(rig, folder);
        await DrainAsync();

        vm.ClearCredentialCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);

        folder.Credential.Should().BeNull();
        rig.VerifyNothingDeleted();
    }

    // --- Delete from the tree ---

    [AvaloniaFact]
    public async Task DeleteConnection_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);

        await rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(conn, rig.Tree));

        rig.Profiles.Should().NotContain(conn);
        rig.VerifyDeleted(KeyOf(conn));
    }

    [AvaloniaFact]
    public async Task DeleteFolder_DeletesItsKeychainEntry()
    {
        var rig = new Rig();
        var folder = rig.Add(Folder("Production"));
        folder.Credential = Keychain(folder);

        await rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(folder, rig.Tree));

        rig.VerifyDeleted(KeyOf(folder));
    }

    [AvaloniaFact]
    public async Task DeleteConnection_UsesTheCredentialAsStored_NotTheNodesStaleCopy()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        var stale = new ConnectionProfile { Id = conn.Id, Name = "prod", ProtocolId = "ssh", Host = "h.example.com" };

        await rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(stale, rig.Tree));

        rig.VerifyDeleted(KeyOf(conn));
    }

    [AvaloniaFact]
    public async Task DeleteConnection_KeepsAnEntryItsCopyStillUses()
    {
        var rig = new Rig();
        var original = rig.Add(Connection("prod"));
        original.Credential = Keychain(original);
        var copy = rig.Add(Connection("prod (copy)"));
        copy.Credential = original.Credential;

        await rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(original, rig.Tree));

        rig.Profiles.Should().ContainSingle().Which.Should().BeSameAs(copy);
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task DeleteConnection_WithAVaultCredential_DeletesNothingFromTheKeychain()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = new CredentialReference("bitwarden", "item-42");

        await rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(conn, rig.Tree));

        rig.Profiles.Should().BeEmpty();
        rig.VerifyNothingDeleted();
    }

    [AvaloniaFact]
    public async Task DeleteConnection_WhenTheKeychainCantDelete_StillDeletesTheProfile()
    {
        var rig = new Rig();
        var conn = rig.Add(Connection("prod"));
        conn.Credential = Keychain(conn);
        rig.Writer.Setup(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("keychain is locked"));

        var act = () => rig.Tree.DeleteNodeAsync(new ConnectionNodeViewModel(conn, rig.Tree));

        await act.Should().NotThrowAsync();
        rig.Profiles.Should().BeEmpty();
    }
}
