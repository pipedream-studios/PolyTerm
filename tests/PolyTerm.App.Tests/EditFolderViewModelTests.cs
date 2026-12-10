using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="EditFolderViewModel"/> and <see cref="EditFolderWindow"/>: parent-folder choices,
/// loading/saving/clearing inheritable folder defaults (Host, Port, Username, Credential), port validation,
/// ancestor inheritance hints, and vault/keychain credential binding (issue #590).
/// </summary>
public sealed class EditFolderViewModelTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private static ConnectionProfile Folder(
        string name,
        Guid? parent = null,
        string? host = null,
        int? port = null,
        string? username = null,
        CredentialReference? credential = null)
    {
        var settings = new Dictionary<string, JsonElement>();
        if (username is not null)
            settings[ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement(username);

        return new ConnectionProfile
        {
            Name       = name,
            IsFolder   = true,
            ProtocolId = "",
            ParentId   = parent,
            Host       = host,
            Port       = port,
            Credential = credential,
            Settings   = settings,
        };
    }

    private static (EditFolderViewModel Vm, Mock<IProfileStore> Store) MakeViewModel(
        ConnectionProfile folder,
        IReadOnlyList<ConnectionProfile>? allProfiles = null,
        ICredentialWriter? credWriter = null,
        IReadOnlyList<ICredentialProvider>? providers = null)
    {
        var profiles = allProfiles ?? [folder];
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profiles);
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        var sessions = new Mock<ISessionManager>();
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns([]);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        var vm = new EditFolderViewModel(store.Object, folder, tree, credWriter, providers);
        return (vm, store);
    }

    private static async Task DrainAsync(CancellationToken ct)
    {
        await Task.Delay(50, ct);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void ParentChoices_ExcludeTheFolderAndItsDescendants()
    {
        var a = Folder("A");
        var b = Folder("B", a.Id);
        var c = Folder("C", b.Id);
        var d = Folder("D");
        var conn = new ConnectionProfile { Name = "srv", ProtocolId = "ssh", Host = "h", ParentId = d.Id };

        var choices = EditFolderViewModel.BuildParentChoices([a, b, c, d, conn], a);

        choices.Select(f => f.DisplayName).Should().Equal("— Root —", "D");
    }

    [Fact]
    public void ParentChoices_ForALeafFolder_OfferEveryOtherFolderWithItsPath()
    {
        var a = Folder("A");
        var b = Folder("B", a.Id);
        var c = Folder("C");

        var choices = EditFolderViewModel.BuildParentChoices([a, b, c], c);

        choices.Select(f => f.DisplayName).Should().Equal("— Root —", "A", "A / B");
        choices[0].Id.Should().BeNull();
    }

    [AvaloniaFact]
    public void Constructor_LoadsExistingFolderDefaults()
    {
        var folder = Folder("Prod", host: "bastion.internal", port: 2222, username: "ops");

        var (vm, _) = MakeViewModel(folder);

        vm.Name.Should().Be("Prod");
        vm.Host.Should().Be("bastion.internal");
        vm.PortText.Should().Be("2222");
        vm.Username.Should().Be("ops");
        vm.PortError.Should().BeNull();
        vm.SaveCommand.CanExecute(null).Should().BeTrue();
    }

    [AvaloniaFact]
    public void Constructor_WithUnsetDefaults_LoadsEmptyFields()
    {
        var folder = Folder("Empty", username: "   ");

        var (vm, _) = MakeViewModel(folder);

        vm.Host.Should().BeEmpty();
        vm.PortText.Should().BeEmpty();
        vm.Username.Should().BeEmpty();
        vm.PortError.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task SaveAsync_PersistsTrimmedHostPortAndUsername_AndPreservesOtherSettings()
    {
        var folder = Folder("Prod");
        folder.Settings["customKey"] = JsonSerializer.SerializeToElement("keep-me");
        var (vm, store) = MakeViewModel(folder);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        var closed = false;
        vm.RequestClose += (_, _) => closed = true;

        vm.Name = "  Production  ";
        vm.Host = "  10.0.0.5  ";
        vm.PortText = " 2222 ";
        vm.Username = "  deploy  ";

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Name.Should().Be("Production");
        saved.Host.Should().Be("10.0.0.5");
        saved.Port.Should().Be(2222);
        saved.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey);
        saved.Settings[ProfileInheritance.UsernameSettingKey].GetString().Should().Be("deploy");
        saved.Settings.Should().ContainKey("customKey");
        saved.Settings["customKey"].GetString().Should().Be("keep-me");
        vm.Saved.Should().BeTrue();
        closed.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task SaveAsync_WhenFieldsAreClearedOrWhitespace_PersistsNullAndOmitsUsernameKey()
    {
        var folder = Folder("Prod", host: "old.example.com", port: 2222, username: "ops");
        folder.Settings["customKey"] = JsonSerializer.SerializeToElement("keep-me");
        var (vm, store) = MakeViewModel(folder);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Host = "   ";
        vm.PortText = "  ";
        vm.Username = "   ";

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Host.Should().BeNull("blank host must store null rather than an empty string");
        saved.Port.Should().BeNull("blank port must store null");
        saved.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey,
            "blank username must remove the key from Settings");
        saved.Settings.Should().ContainKey("customKey");
    }

    [AvaloniaTheory]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("1", true, 1)]
    [InlineData("22", true, 22)]
    [InlineData(" 3389 ", true, 3389)]
    [InlineData("65535", true, 65535)]
    [InlineData("0", false, null)]
    [InlineData("65536", false, null)]
    [InlineData("-22", false, null)]
    [InlineData("+22", false, null)]
    [InlineData("abc", false, null)]
    [InlineData("22.5", false, null)]
    [InlineData("999999999999", false, null)]
    public void PortValidation_AcceptsBlankOrRange1To65535_AndBlocksSaveOtherwise(
        string input, bool expectedValid, int? expectedPort)
    {
        EditFolderViewModel.TryParsePort(input, out var parsed).Should().Be(expectedValid);
        parsed.Should().Be(expectedPort);

        var (vm, _) = MakeViewModel(Folder("Prod"));
        vm.PortText = input;

        vm.SaveCommand.CanExecute(null).Should().Be(expectedValid);
        if (expectedValid)
            vm.PortError.Should().BeNull();
        else
            vm.PortError.Should().Contain("1").And.Contain("65535");
    }

    [AvaloniaFact]
    public void NameValidation_BlankNameDisablesSave()
    {
        var (vm, _) = MakeViewModel(Folder("Prod"));

        vm.Name = "   ";

        vm.SaveCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task AncestorHints_ShowParentDefaults_AndUpdateWhenParentChanges()
    {
        var cred = new CredentialReference("bitwarden", "item-1");
        var root = Folder("Corp", host: "corp.example.com", port: 2222, username: "corp-admin", credential: cred);
        var sub = Folder("EU", parent: root.Id, host: "eu.example.com");
        var child = Folder("Web", parent: sub.Id);
        var other = Folder("Isolated");

        var (vm, _) = MakeViewModel(child, [root, sub, child, other]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.HostPlaceholder.Should().Be("eu.example.com (from EU)", "nearest ancestor wins for Host");
        vm.PortPlaceholder.Should().Be("2222 (from Corp)", "outer ancestor supplies Port");
        vm.UsernamePlaceholder.Should().Be("corp-admin (from Corp)", "outer ancestor supplies Username");
        vm.InheritedCredentialHint.Should().Contain("Corp");

        vm.SelectedParent = vm.Parents.Single(p => p.Id == other.Id);

        vm.HostPlaceholder.Should().Contain("inherit from parent folder");
        vm.PortPlaceholder.Should().Be("Optional");
        vm.UsernamePlaceholder.Should().Contain("inherit from parent folder");
        vm.InheritedCredentialHint.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task AncestorCredentialHint_HidesWhenFolderHasCredential_AndShowsAfterClear()
    {
        var parentCred = new CredentialReference("bitwarden", "parent-item");
        var ownCred = new CredentialReference("bitwarden", "own-item");
        var parent = Folder("Corp", credential: parentCred);
        var child = Folder("App", parent: parent.Id, credential: ownCred);

        var (vm, _) = MakeViewModel(child, [parent, child]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.InheritedCredentialHint.Should().BeNull("folder already has its own credential");

        vm.ClearCredentialCommand.Execute(null);

        vm.InheritedCredentialHint.Should().Contain("Corp");

        vm.Password = "new-secret";
        vm.InheritedCredentialHint.Should().BeNull("typing a password will bind a keychain credential");
    }

    [AvaloniaFact]
    public void HasCredentialProviders_ReflectsWhetherAnyWerePassedIn()
    {
        MakeViewModel(Folder("A")).Vm.HasCredentialProviders.Should().BeFalse();

        var provider = new Mock<ICredentialProvider>();
        MakeViewModel(Folder("A"), providers: [provider.Object]).Vm.HasCredentialProviders.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task BrowseCredentialCommand_OnSelection_SetsLabelAndSavesWithoutCallingWriter()
    {
        var writer = new Mock<ICredentialWriter>();
        var folder = Folder("Prod");
        var (vm, store) = MakeViewModel(folder, credWriter: writer.Object);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Password = "ignored-when-vault-picked";
        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-42", DisplayName = "prod-login", Username = "root" },
                "Bitwarden"));

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: prod-login (root)");
        vm.Username.Should().BeEmpty("picking a credential must not copy its username into the folder's Username field");
        vm.UsernamePlaceholder.Should().Be("root (from the credential)");

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Credential.Should().Be(new CredentialReference("bitwarden", "item-42"));
        writer.Verify(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task BrowseCredentialCommand_PickingAnSshKey_LabelsItAsKeyAndSavesReference()
    {
        var folder = Folder("Linux");
        var (vm, store) = MakeViewModel(folder);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.OpenCredentialPickerAsync = () => Task.FromResult<CredentialPickResult?>(
            new CredentialPickResult(
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "key-7", DisplayName = "deploy key", Kind = CredentialKind.SshKey },
                "Bitwarden"));

        await vm.BrowseCredentialCommand.ExecuteAsync(null);

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: deploy key (SSH key)");

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved!.Credential.Should().Be(new CredentialReference("bitwarden", "key-7"));
    }

    [AvaloniaFact]
    public async Task SaveAsync_WithTypedPassword_WritesToKeychainAndSavesReference()
    {
        var folder = Folder("Prod");
        var expectedRef = new CredentialReference(OsKeychainProvider.Id, $"PolyTerm/{folder.Id}|ops");
        var writer = new Mock<ICredentialWriter>();
        writer.Setup(w => w.WriteAsync($"PolyTerm/{folder.Id}", "ops", "hunter2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedRef);

        var (vm, store) = MakeViewModel(folder, credWriter: writer.Object);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Username = " ops ";
        vm.Password = "hunter2";

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Credential.Should().Be(expectedRef);
        writer.Verify(w => w.WriteAsync($"PolyTerm/{folder.Id}", "ops", "hunter2", It.IsAny<CancellationToken>()), Times.Once);
    }

    [AvaloniaFact]
    public async Task SaveAsync_WhenKeychainWriteFails_ShowsErrorAndLeavesFolderUnchanged()
    {
        var folder = Folder("Prod", host: "old.example.com", port: 22);
        var writer = new Mock<ICredentialWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("user denied keychain access"));

        var (vm, store) = MakeViewModel(folder, credWriter: writer.Object);
        await DrainAsync(TestContext.Current.CancellationToken);

        var closed = false;
        vm.RequestClose += (_, _) => closed = true;

        vm.Host = "new.example.com";
        vm.Password = "secret";

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        vm.SaveError.Should().Contain("user denied keychain access");
        vm.Saved.Should().BeFalse();
        closed.Should().BeFalse();
        folder.Host.Should().Be("old.example.com", "a failed keychain write must not partially mutate the folder");
        store.Verify(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task ExistingCredential_ResolvesLabelOnLoad_AndClearDetachesOnSave()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)
            [
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-9", DisplayName = "shared", Username = "admin" },
            ]);

        var folder = Folder("Prod", credential: new CredentialReference("bitwarden", "item-9"));
        var (vm, store) = MakeViewModel(folder, providers: [provider.Object]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedCredentialLabel.Should().Be("Bitwarden: shared (admin)");
        vm.PasswordPlaceholder.Should().Contain("keep existing");

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.ClearCredentialCommand.Execute(null);
        vm.SelectedCredentialLabel.Should().BeNull();
        vm.PasswordPlaceholder.Should().NotContain("keep existing");

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Credential.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task ExistingKeychainCredential_DescribesFromReference_AndIsPreservedWhenUnchanged()
    {
        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var credRef = new CredentialReference(OsKeychainProvider.Id, "PolyTerm/folder-1|ops");
        var folder = Folder("Prod", credential: credRef);

        var (vm, store) = MakeViewModel(folder, providers: [provider]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedCredentialLabel.Should().Be("OS Keychain: saved password (ops)");
        vm.UsernamePlaceholder.Should().Be("ops (from the credential)");

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Host = "bastion.example.com";
        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved!.Credential.Should().Be(credRef);
    }

    [AvaloniaFact]
    public async Task ExistingCredential_WhenProviderIsUnregistered_ShowsFallbackLabel()
    {
        var folder = Folder("Prod", credential: new CredentialReference("bitwarden", "item-9"));
        var (vm, _) = MakeViewModel(folder, providers: []);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedCredentialLabel.Should().Contain("bitwarden");
    }

    [AvaloniaFact]
    public async Task EditFolderWindow_DefaultSize_FitsAllFieldsWithoutScrolling_AndReservesScrollbarPadding()
    {
        var parent = Folder("Corp", credential: new CredentialReference("bitwarden", "item-1"));
        var child = Folder("App", parent: parent.Id);
        var (vm, _) = MakeViewModel(child, [parent, child]);
        await DrainAsync(TestContext.Current.CancellationToken);

        var window = new EditFolderWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single();
            scroller.Padding.Right.Should().BeGreaterThanOrEqualTo(12,
                "right padding keeps the overlay scrollbar off the text boxes when resized smaller");
            scroller.Extent.Height.Should().BeLessThanOrEqualTo(scroller.Viewport.Height,
                "all fields including the Browse Vault row and inherited-credential hint should fit at the default window height without scrolling");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void EditFolderWindow_WiresCredentialPickerAndCloseOnDataContext()
    {
        var (vm, _) = MakeViewModel(Folder("Prod"));
        var window = new EditFolderWindow { DataContext = vm };
        window.Show();
        try
        {
            vm.OpenCredentialPickerAsync.Should().NotBeNull();
        }
        finally
        {
            window.Close();
        }
    }
}
