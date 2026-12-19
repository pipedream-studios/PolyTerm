using System.Text.Json;
using Avalonia.Automation;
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
/// Covers per-field folder inheritance in <see cref="NewConnectionViewModel"/> and <see cref="NewConnectionWindow"/>
/// (issue #593): toggle availability, live ancestor previews, parent-folder switching, <c>CanSave</c> validation,
/// credential warnings, persisted <see cref="ConnectionProfile"/> values, and preserving existing flags on edit.
/// </summary>
public sealed class NewConnectionViewModelInheritanceTests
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

    private static (NewConnectionViewModel Vm, Mock<IProfileStore> Store) MakeViewModel(
        IReadOnlyList<ConnectionProfile>? allProfiles = null,
        ConnectionProfile? existing = null,
        ICredentialWriter? credWriter = null,
        IReadOnlyList<ICredentialProvider>? providers = null,
        IReadOnlyList<(string Id, int DefaultPort)>? extraProtocols = null)
    {
        var profiles = allProfiles ?? [];
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profiles);
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        var sessions = new Mock<ISessionManager>();

        string? reason = null;
        var descriptors = new List<IProtocolDescriptor>();
        void AddProtocol(string id, int defaultPort)
        {
            var d = new Mock<IProtocolDescriptor>();
            d.Setup(x => x.Id).Returns(id);
            d.Setup(x => x.DisplayName).Returns(id.ToUpperInvariant());
            d.Setup(x => x.DefaultPort).Returns(defaultPort);
            d.Setup(x => x.IsAvailable(out reason)).Returns(true);
            descriptors.Add(d.Object);
        }

        AddProtocol("ssh", 22);
        foreach (var (id, defaultPort) in extraProtocols ?? [])
            AddProtocol(id, defaultPort);

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns(descriptors);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        var vm = new NewConnectionViewModel(store.Object, tree, registry.Object, existing, credWriter,
            credentialProviders: providers ?? []);
        return (vm, store);
    }

    private static async Task DrainAsync(CancellationToken ct)
    {
        await Task.Delay(50, ct);
        Dispatcher.UIThread.RunJobs();
    }

    private static T FindByAutomationId<T>(Window window, string automationId) where T : Control =>
        window.GetVisualDescendants()
            .OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == automationId);

    /// <summary>Issue #646: the address a vault that can't list its entries looks them up by.</summary>
    [AvaloniaFact]
    public async Task CredentialLookupAddress_UsesWhatTheDialogShows_InheritedOrTyped()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 2222);
        var (vm, _) = MakeViewModel([prod]);
        await DrainAsync(TestContext.Current.CancellationToken);
        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == "ssh");

        vm.CredentialLookupAddress.Should().BeNull("there's no host yet");

        vm.Host = " example.org ";
        vm.PortText = "";
        vm.CredentialLookupAddress.Should().Be("ssh://example.org:22");

        vm.Host = "fe80::1";
        vm.PortText = "2200";
        vm.CredentialLookupAddress.Should().Be("ssh://[fe80::1]:2200");

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.InheritHost = true;
        vm.InheritPort = true;
        vm.CredentialLookupAddress.Should().Be("ssh://10.0.0.1:2222");
    }

    [AvaloniaFact]
    public async Task Toggles_AreUnavailableAtRoot_AndAvailableInsideAFolder()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 2222, username: "ops");
        var (vm, _) = MakeViewModel([prod]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.IsInFolder.Should().BeFalse();
        vm.CanInheritHost.Should().BeFalse();
        vm.CanInheritPort.Should().BeFalse();
        vm.CanInheritUsername.Should().BeFalse();
        vm.CanInheritCredential.Should().BeFalse();

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);

        vm.IsInFolder.Should().BeTrue();
        vm.CanInheritHost.Should().BeTrue();
        vm.CanInheritPort.Should().BeTrue();
        vm.CanInheritUsername.Should().BeTrue();
        vm.CanInheritCredential.Should().BeTrue();
    }

    [AvaloniaTheory]
    [InlineData("ssh", true, true, true, true)]
    [InlineData("rdp", true, true, true, true)]
    [InlineData("rlogin", true, true, true, true)]
    [InlineData("telnet", true, true, true, true)]
    [InlineData("vnc", true, true, false, true)]
    [InlineData("http", true, true, false, false)]
    [InlineData("https", true, true, false, false)]
    [InlineData("serial", false, false, false, false)]
    public async Task Toggles_RespectProtocolApplicability(
        string protocolId,
        bool expectHost,
        bool expectPort,
        bool expectUsername,
        bool expectCredential)
    {
        var prod = Folder("Production");
        var (vm, _) = MakeViewModel(
            [prod],
            extraProtocols:
            [
                ("rdp", 3389),
                ("rlogin", 513),
                ("telnet", 23),
                ("vnc", 5900),
                ("http", 80),
                ("https", 443),
                ("serial", 0),
            ]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == protocolId);

        vm.CanInheritHost.Should().Be(expectHost);
        vm.CanInheritPort.Should().Be(expectPort);
        vm.CanInheritUsername.Should().Be(expectUsername);
        vm.CanInheritCredential.Should().Be(expectCredential);
    }

    [AvaloniaFact]
    public async Task LivePreview_ResolvesNearestAncestor_AndUpdatesWhenParentFolderSwitches()
    {
        var bwCred = new CredentialReference("bitwarden", "item-corp");
        var keychainCred = new CredentialReference(OsKeychainProvider.Id, "PolyTerm/staging|stg-user");

        var bwProvider = new Mock<ICredentialProvider>();
        bwProvider.Setup(p => p.ProviderId).Returns("bitwarden");
        bwProvider.Setup(p => p.DisplayName).Returns("Bitwarden");
        bwProvider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)
            [
                new CredentialSummary { ProviderId = "bitwarden", ItemRef = "item-corp", DisplayName = "corp-ssh", Username = "root" },
            ]);
        var keychainProvider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);

        var corp = Folder("Corp", host: "corp.internal", port: 2222, username: "corp-ops", credential: bwCred);
        var prod = Folder("Production", parent: corp.Id, host: "10.0.0.1");
        var staging = Folder("Staging", host: "10.0.1.1", credential: keychainCred);
        var empty = Folder("Empty");

        var (vm, _) = MakeViewModel([corp, prod, staging, empty], providers: [bwProvider.Object, keychainProvider]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.InheritHost = true;
        vm.InheritPort = true;
        vm.InheritUsername = true;
        vm.InheritCredential = true;
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.InheritedHostPreview.Should().Be("10.0.0.1 (from Production)", "nearest folder wins for Host");
        vm.InheritedPortPreview.Should().Be("2222 (from Corp)", "outer folder supplies Port");
        vm.InheritedUsernamePreview.Should().Be("corp-ops (from Corp)", "outer folder supplies Username");
        vm.InheritedCredentialPreview.Should().Be("Bitwarden: corp-ssh (root) (from Corp)");
        vm.IsHostInheritanceMissing.Should().BeFalse();
        vm.IsPortInheritanceMissing.Should().BeFalse();
        vm.IsUsernameInheritanceMissing.Should().BeFalse();
        vm.IsCredentialInheritanceMissing.Should().BeFalse();

        // Switch parent folder to Staging: Host and Credential update; Port and Username report missing.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == staging.Id);

        vm.InheritedHostPreview.Should().Be("10.0.1.1 (from Staging)");
        vm.InheritedPortPreview.Should().Be("No parent folder sets a port");
        vm.InheritedUsernamePreview.Should().Be("No parent folder sets a username");
        vm.InheritedCredentialPreview.Should().Be("OS Keychain: saved password (stg-user) (from Staging)");
        vm.IsHostInheritanceMissing.Should().BeFalse();
        vm.IsPortInheritanceMissing.Should().BeTrue();
        vm.IsUsernameInheritanceMissing.Should().BeTrue();
        vm.IsCredentialInheritanceMissing.Should().BeFalse();

        // Switch parent folder to Empty: all four report missing.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == empty.Id);

        vm.InheritedHostPreview.Should().Be("No parent folder sets a host");
        vm.InheritedPortPreview.Should().Be("No parent folder sets a port");
        vm.InheritedUsernamePreview.Should().Be("No parent folder sets a username");
        vm.InheritedCredentialPreview.Should().Be("No parent folder sets a credential");
        vm.IsHostInheritanceMissing.Should().BeTrue();
        vm.IsPortInheritanceMissing.Should().BeTrue();
        vm.IsUsernameInheritanceMissing.Should().BeTrue();
        vm.IsCredentialInheritanceMissing.Should().BeTrue();

        // Switch back to Root: inheritance deactivates and previews clear.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id is null);

        vm.IsHostInherited.Should().BeFalse();
        vm.IsPortInherited.Should().BeFalse();
        vm.IsUsernameInherited.Should().BeFalse();
        vm.IsCredentialInherited.Should().BeFalse();
        vm.InheritedHostPreview.Should().BeNull();
        vm.InheritedPortPreview.Should().BeNull();
        vm.InheritedUsernamePreview.Should().BeNull();
        vm.InheritedCredentialPreview.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task CanSave_AllowsBlankHostWhenInheritingHost_AndBlocksAgainWhenUncheckedOrAtRoot()
    {
        var prod = Folder("Production", host: "10.0.0.1");
        var empty = Folder("Empty");
        var (vm, _) = MakeViewModel([prod, empty]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.Name = "web-01";
        vm.Host = "";
        vm.SaveCommand.CanExecute(null).Should().BeFalse("blank host at root cannot save");

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.SaveCommand.CanExecute(null).Should().BeFalse("host inheritance is not enabled yet");

        vm.InheritHost = true;
        vm.SaveCommand.CanExecute(null).Should().BeTrue("inheriting host satisfies the host requirement");

        // Still allowed in an empty folder so users can configure the folder afterwards.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == empty.Id);
        vm.SaveCommand.CanExecute(null).Should().BeTrue();

        // Moving back to Root deactivates inheritance, so a blank host can no longer save.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id is null);
        vm.SaveCommand.CanExecute(null).Should().BeFalse();

        // Moving back to a folder and unchecking InheritHost blocks save until Host is entered.
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.SaveCommand.CanExecute(null).Should().BeTrue();
        vm.InheritHost = false;
        vm.SaveCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task SaveAsync_WhenAllFieldsInherited_PersistsNullsOmitsUsernameSetsMask_AndResolvesFromAncestors()
    {
        var folderCred = new CredentialReference(OsKeychainProvider.Id, "PolyTerm/prod|ops");
        var prod = Folder("Production", host: "10.0.0.1", port: 2222, username: "deploy", credential: folderCred);

        var credWriter = new Mock<ICredentialWriter>();
        var (vm, store) = MakeViewModel([prod], credWriter: credWriter.Object);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Name = "app-01";
        vm.Host = "ignored.local";
        vm.PortText = "9999";
        vm.Username = "ignored-user";
        vm.Password = "ignored-password";
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.InheritHost = true;
        vm.InheritPort = true;
        vm.InheritUsername = true;
        vm.InheritCredential = true;

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.ParentId.Should().Be(prod.Id);
        saved.Host.Should().BeNull();
        saved.Port.Should().BeNull();
        saved.Credential.Should().BeNull();
        saved.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        saved.Inherit.Should().Be(InheritanceMask.All);
        credWriter.Verify(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "inheriting credential must not write a typed password to the keychain");

        // End-to-end check: resolving the persisted profile through ProfileInheritance yields the folder's values.
        var byId = new Dictionary<Guid, ConnectionProfile> { [prod.Id] = prod, [saved.Id] = saved };
        var resolved = ProfileInheritance.Resolve(saved, byId);
        resolved.Host.Should().Be("10.0.0.1");
        resolved.Port.Should().Be(2222);
        resolved.Credential.Should().Be(folderCred);
        ProfileInheritance.TryGetNonEmptyUsername(resolved.Settings, out var resolvedUser).Should().BeTrue();
        resolvedUser.Should().Be("deploy");
    }

    [AvaloniaFact]
    public async Task EditExistingProfile_PreservesInheritFlags_AndFillsDefaultPortWhenUnchecked()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 3390, username: "admin");
        var ownCred = new CredentialReference("bitwarden", "own-cred");
        var existing = new ConnectionProfile
        {
            Name       = "rdp-01",
            ProtocolId = "rdp",
            ParentId   = prod.Id,
            Host       = null,
            Port       = null,
            Credential = ownCred,
            Inherit    = InheritanceMask.Host | InheritanceMask.Port | InheritanceMask.Settings,
        };

        var (vm, store) = MakeViewModel([prod, existing], existing: existing, extraProtocols: [("rdp", 3389)]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.InheritHost.Should().BeTrue();
        vm.InheritPort.Should().BeTrue();
        vm.InheritUsername.Should().BeTrue();
        vm.InheritCredential.Should().BeFalse();
        vm.PortText.Should().BeEmpty("inherited null port should not display a misleading default while disabled");
        vm.SaveCommand.CanExecute(null).Should().BeTrue();

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.Name = "rdp-01-renamed";
        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.Name.Should().Be("rdp-01-renamed");
        saved.Host.Should().BeNull();
        saved.Port.Should().BeNull();
        saved.Credential.Should().Be(ownCred);
        saved.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        saved.Inherit.Should().Be(InheritanceMask.Host | InheritanceMask.Port | InheritanceMask.Settings);

        // Unchecking InheritPort prefills the protocol default port when PortText was blank.
        vm.InheritPort = false;
        vm.PortText.Should().Be("3389");
    }

    [AvaloniaFact]
    public async Task MovingExistingInheritingProfileToRoot_ClearsInheritMaskOnSave()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 2222);
        var existing = new ConnectionProfile
        {
            Name       = "srv",
            ProtocolId = "ssh",
            ParentId   = prod.Id,
            Host       = null,
            Port       = null,
            Inherit    = InheritanceMask.Host | InheritanceMask.Port,
        };

        var (vm, store) = MakeViewModel([prod, existing], existing: existing);
        await DrainAsync(TestContext.Current.CancellationToken);

        ConnectionProfile? saved = null;
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        vm.SelectedFolder = vm.Folders.Single(f => f.Id is null);
        vm.Host = "standalone.example.com";
        vm.PortText = "22";

        await vm.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        saved.Should().NotBeNull();
        saved!.ParentId.Should().BeNull();
        saved.Inherit.Should().Be(InheritanceMask.None);
        saved.Host.Should().Be("standalone.example.com");
        saved.Port.Should().Be(22);
    }

    [AvaloniaFact]
    public async Task InheritedCredential_SuppressesMissingCredentialWarning_AndSuppliesUsernamePlaceholder()
    {
        var keychainProvider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var prod = Folder("Production", credential: new CredentialReference(OsKeychainProvider.Id, "PolyTerm/prod|ops"));
        var empty = Folder("Empty");

        var (vm, _) = MakeViewModel([prod, empty], providers: [keychainProvider]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.ShowCredentialWarning.Should().BeTrue();
        vm.UsernamePlaceholder.Should().BeNull();

        vm.InheritCredential = true;
        vm.ShowCredentialWarning.Should().BeFalse("an ancestor folder supplies a credential");
        vm.UsernamePlaceholder.Should().Be("ops (from the credential)");

        vm.InheritUsername = true;
        vm.UsernamePlaceholder.Should().BeNull("username itself is inherited from the folder");

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == empty.Id);
        vm.ShowCredentialWarning.Should().BeTrue("no ancestor sets a credential in the empty folder");
    }

    [AvaloniaFact]
    public async Task InheritedSshKeyCredential_OnNonSshProtocol_ShowsWarning()
    {
        var bwProvider = new Mock<ICredentialProvider>();
        bwProvider.Setup(p => p.ProviderId).Returns("bitwarden");
        bwProvider.Setup(p => p.DisplayName).Returns("Bitwarden");
        bwProvider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            (IReadOnlyList<CredentialSummary>)
            [
                new CredentialSummary
                {
                    ProviderId = "bitwarden",
                    ItemRef = "key-1",
                    DisplayName = "deploy key",
                    Kind = CredentialKind.SshKey,
                },
            ]);

        var prod = Folder("Production", credential: new CredentialReference("bitwarden", "key-1"));
        var (vm, _) = MakeViewModel([prod], providers: [bwProvider.Object], extraProtocols: [("rdp", 3389)]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);
        vm.InheritCredential = true;
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.ShowCredentialWarning.Should().BeFalse("SSH can use the inherited SSH key");

        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == "rdp");
        vm.ShowCredentialWarning.Should().BeTrue();
        vm.CredentialWarningText.Should().Contain("inherited vault entry is an SSH key");
    }

    [AvaloniaFact]
    public async Task NewConnectionWindow_InheritTogglesDisableInputs_AndShowPreviewTextAndPadding()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 2222);
        var existing = new ConnectionProfile
        {
            Name       = "web-01",
            ProtocolId = "ssh",
            ParentId   = prod.Id,
            Host       = null,
            Port       = null,
            Inherit    = InheritanceMask.Host | InheritanceMask.Port | InheritanceMask.Settings | InheritanceMask.Credential,
        };
        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var (vm, _) = MakeViewModel([prod, existing], existing: existing, providers: [provider]);
        await DrainAsync(TestContext.Current.CancellationToken);

        var window = new NewConnectionWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            FindByAutomationId<CheckBox>(window, "InheritHostCheckBox").IsVisible.Should().BeTrue();
            FindByAutomationId<CheckBox>(window, "InheritPortCheckBox").IsVisible.Should().BeTrue();
            FindByAutomationId<CheckBox>(window, "InheritUsernameCheckBox").IsVisible.Should().BeTrue();
            FindByAutomationId<CheckBox>(window, "InheritCredentialCheckBox").IsVisible.Should().BeTrue();

            FindByAutomationId<TextBox>(window, "ConnectionHostInput").IsEnabled.Should().BeFalse();
            FindByAutomationId<TextBox>(window, "ConnectionPortInput").IsEnabled.Should().BeFalse();
            FindByAutomationId<TextBox>(window, "ConnectionUsernameInput").IsEnabled.Should().BeFalse();
            FindByAutomationId<TextBox>(window, "ConnectionPasswordInput").IsEnabled.Should().BeFalse();
            FindByAutomationId<Button>(window, "BrowseCredentialButton").IsEnabled.Should().BeFalse();

            var hostPreview = FindByAutomationId<TextBlock>(window, "InheritedHostPreview");
            hostPreview.IsVisible.Should().BeTrue();
            hostPreview.Text.Should().Be("10.0.0.1 (from Production)");
            hostPreview.Classes.Should().NotContain("missing");

            var portPreview = FindByAutomationId<TextBlock>(window, "InheritedPortPreview");
            portPreview.IsVisible.Should().BeTrue();
            portPreview.Text.Should().Be("2222 (from Production)");
            portPreview.Classes.Should().NotContain("missing");

            var userPreview = FindByAutomationId<TextBlock>(window, "InheritedUsernamePreview");
            userPreview.IsVisible.Should().BeTrue();
            userPreview.Text.Should().Be("No parent folder sets a username");
            userPreview.Classes.Should().Contain("missing");

            var credPreview = FindByAutomationId<TextBlock>(window, "InheritedCredentialPreview");
            credPreview.IsVisible.Should().BeTrue();
            credPreview.Text.Should().Be("No parent folder sets a credential");
            credPreview.Classes.Should().Contain("missing");

            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single();
            scroller.Padding.Right.Should().BeGreaterThanOrEqualTo(12);
            scroller.Extent.Height.Should().BeLessThanOrEqualTo(scroller.Viewport.Height,
                "all Connection tab fields including all four inheritance previews should fit at the default window height without scrolling");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task NewConnectionWindow_BlanksDisabledInputsWhileInheriting_AndRestoresValuesWhenUnticked()
    {
        var prod = Folder("Production", host: "10.0.0.1", port: 2222, username: "deploy");
        var (vm, _) = MakeViewModel([prod]);
        await DrainAsync(TestContext.Current.CancellationToken);

        vm.SelectedFolder = vm.Folders.Single(f => f.Id == prod.Id);

        var window = new NewConnectionWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var hostInput = FindByAutomationId<TextBox>(window, "ConnectionHostInput");
            var portInput = FindByAutomationId<TextBox>(window, "ConnectionPortInput");
            var userInput = FindByAutomationId<TextBox>(window, "ConnectionUsernameInput");
            var passInput = FindByAutomationId<TextBox>(window, "ConnectionPasswordInput");

            // Typing directly into the inputs updates the view model via two-way binding.
            hostInput.Text = "k.example";
            portInput.Text = "2200";
            userInput.Text = "alice";
            passInput.Text = "secret";
            Dispatcher.UIThread.RunJobs();

            vm.Host.Should().Be("k.example");
            vm.PortText.Should().Be("2200");
            vm.Username.Should().Be("alice");
            vm.Password.Should().Be("secret");
            passInput.PlaceholderText.Should().NotBeNullOrEmpty();

            // Ticking inherit blanks the disabled inputs and hides the password placeholder so they
            // do not show stale values directly above the inherited previews.
            vm.InheritHost = true;
            vm.InheritPort = true;
            vm.InheritUsername = true;
            vm.InheritCredential = true;
            Dispatcher.UIThread.RunJobs();

            hostInput.IsEnabled.Should().BeFalse();
            portInput.IsEnabled.Should().BeFalse();
            userInput.IsEnabled.Should().BeFalse();
            passInput.IsEnabled.Should().BeFalse();
            hostInput.Text.Should().BeEmpty();
            portInput.Text.Should().BeEmpty();
            userInput.Text.Should().BeEmpty();
            passInput.Text.Should().BeEmpty();
            passInput.PlaceholderText.Should().BeNull();

            // Unticking inherit re-enables the inputs and restores the previously typed values.
            vm.InheritHost = false;
            vm.InheritPort = false;
            vm.InheritUsername = false;
            vm.InheritCredential = false;
            Dispatcher.UIThread.RunJobs();

            hostInput.IsEnabled.Should().BeTrue();
            portInput.IsEnabled.Should().BeTrue();
            userInput.IsEnabled.Should().BeTrue();
            passInput.IsEnabled.Should().BeTrue();
            hostInput.Text.Should().Be("k.example");
            portInput.Text.Should().Be("2200");
            userInput.Text.Should().Be("alice");
            passInput.Text.Should().Be("secret");
            passInput.PlaceholderText.Should().NotBeNullOrEmpty();

            // Switching to Root while inherited also restores the values.
            vm.InheritHost = true;
            Dispatcher.UIThread.RunJobs();
            hostInput.Text.Should().BeEmpty();

            vm.SelectedFolder = vm.Folders.Single(f => f.Id is null);
            Dispatcher.UIThread.RunJobs();
            hostInput.IsEnabled.Should().BeTrue();
            hostInput.Text.Should().Be("k.example");
        }
        finally
        {
            window.Close();
        }
    }
}
