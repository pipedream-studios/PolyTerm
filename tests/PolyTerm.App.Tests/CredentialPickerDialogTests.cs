using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the search box added to <see cref="CredentialPickerDialog"/> — a growing vault (KeePass,
/// Bitwarden) can easily have more entries than fit comfortably in the picker's fixed-height list, with
/// no way to narrow it down before this.
/// </summary>
public sealed class CredentialPickerDialogTests
{
    private static Mock<ICredentialProvider> MakeProvider(params CredentialSummary[] items)
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.DisplayName).Returns("Test Provider");
        provider.Setup(p => p.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<CredentialSummary>)items);
        return provider;
    }

    private static CredentialPickerDialog OpenWithItems(params CredentialSummary[] items) =>
        new([MakeProvider(items).Object]);

    /// <summary>
    /// Setting TextBox.Text directly (not simulated keyboard input) still raises TextChanged through
    /// Avalonia's dispatcher queue rather than fully synchronously - an empty InvokeAsync flushes it,
    /// same convention already used elsewhere in this test project (ConnectionTreeViewModelTests,
    /// SessionTabViewModelResizeTests) for exactly this reason.
    /// </summary>
    private static async Task SetSearchTextAsync(CredentialPickerDialog window, string text)
    {
        window.FindControl<TextBox>("SearchBox")!.Text = text;
        await Dispatcher.UIThread.InvokeAsync(() => { });
    }

    private static IReadOnlyList<CredentialSummary> VisibleItems(CredentialPickerDialog window) =>
        ((IEnumerable<CredentialSummary>)window.FindControl<ListBox>("ItemsList")!.ItemsSource!).ToList();

    [AvaloniaFact]
    public async Task SearchBox_FiltersByDisplayName()
    {
        var window = OpenWithItems(
            new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "prod-server", Username = "root" },
            new CredentialSummary { ProviderId = "p", ItemRef = "2", DisplayName = "staging-server", Username = "root" });

        await SetSearchTextAsync(window, "prod");

        VisibleItems(window).Should().ContainSingle(i => i.DisplayName == "prod-server");
    }

    [AvaloniaFact]
    public async Task SearchBox_FiltersByUsername()
    {
        var window = OpenWithItems(
            new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "server-a", Username = "alice" },
            new CredentialSummary { ProviderId = "p", ItemRef = "2", DisplayName = "server-b", Username = "bob" });

        await SetSearchTextAsync(window, "alice");

        VisibleItems(window).Should().ContainSingle(i => i.Username == "alice");
    }

    /// <summary>Issue #285: typing an organization, collection or folder name narrows the list to entries in it.</summary>
    [AvaloniaFact]
    public async Task SearchBox_FiltersByLocation()
    {
        var window = OpenWithItems(
            new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "server", Location = "My vault › Servers" },
            new CredentialSummary { ProviderId = "p", ItemRef = "2", DisplayName = "server", Location = "Automation › infra, health" });

        await SetSearchTextAsync(window, "infra");

        VisibleItems(window).Should().ContainSingle(i => i.ItemRef == "2");
    }

    [AvaloniaFact]
    public async Task SearchBox_IsCaseInsensitive()
    {
        var window = OpenWithItems(new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "Prod-Server" });

        await SetSearchTextAsync(window, "PROD");

        VisibleItems(window).Should().ContainSingle();
    }

    [AvaloniaFact]
    public async Task SearchBox_WithNoMatches_ShowsAMatchSpecificMessage_NotTheEmptyVaultMessage()
    {
        var window = OpenWithItems(new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "prod-server" });

        await SetSearchTextAsync(window, "nothing-matches-this");

        VisibleItems(window).Should().BeEmpty();
        window.FindControl<TextBlock>("StatusText")!.Text.Should().Be("No entries match your search.");
    }

    [AvaloniaFact]
    public async Task ClearingTheSearchBox_RestoresTheFullList()
    {
        var window = OpenWithItems(
            new CredentialSummary { ProviderId = "p", ItemRef = "1", DisplayName = "prod-server" },
            new CredentialSummary { ProviderId = "p", ItemRef = "2", DisplayName = "staging-server" });

        await SetSearchTextAsync(window, "prod");
        VisibleItems(window).Should().ContainSingle();

        await SetSearchTextAsync(window, "");

        VisibleItems(window).Should().HaveCount(2);
    }

    private static readonly CredentialSummary PasswordItem =
        new() { ProviderId = "p", ItemRef = "pw", DisplayName = "server", Username = "root" };

    private static readonly CredentialSummary KeyItem =
        new() { ProviderId = "p", ItemRef = "key", DisplayName = "deploy key", Kind = CredentialKind.SshKey, KeyFingerprint = "SHA256:abc123" };

    /// <summary>Issue #283: SSH key entries are meaningless for RDP, VNC, Telnet or Web, so the picker hides them unless asked.</summary>
    [AvaloniaFact]
    public async Task SshKeyEntries_AreHiddenByDefault()
    {
        var window = new CredentialPickerDialog([MakeProvider(PasswordItem, KeyItem).Object]);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        VisibleItems(window).Should().ContainSingle().Which.ItemRef.Should().Be("pw");
    }

    [AvaloniaFact]
    public async Task SshKeyEntries_AreListed_WhenIncluded_AndSearchableByFingerprint()
    {
        var window = new CredentialPickerDialog([MakeProvider(PasswordItem, KeyItem).Object], includeSshKeys: true);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        VisibleItems(window).Should().HaveCount(2);

        await SetSearchTextAsync(window, "abc123");

        VisibleItems(window).Should().ContainSingle().Which.ItemRef.Should().Be("key");
    }

    /// <summary>Issue #485: an entry in the vault's trash is never offered, of either kind.</summary>
    [AvaloniaFact]
    public async Task TrashedEntries_AreNeverListed()
    {
        var trashedPassword = new CredentialSummary { ProviderId = "p", ItemRef = "old-pw", DisplayName = "server", InTrash = true };
        var trashedKey = new CredentialSummary { ProviderId = "p", ItemRef = "old-key", DisplayName = "deploy key", Kind = CredentialKind.SshKey, InTrash = true };

        var window = new CredentialPickerDialog([MakeProvider(PasswordItem, trashedPassword, KeyItem, trashedKey).Object], includeSshKeys: true);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        VisibleItems(window).Select(i => i.ItemRef).Should().BeEquivalentTo(["pw", "key"]);
    }

    /// <summary>Issue #384: a provider that left items out says so under the list; the notice goes when the next provider has none.</summary>
    [AvaloniaFact]
    public async Task BrowseNotice_IsShown_AndClearedWhenSwitchingToAProviderWithoutOne()
    {
        var withNotice = MakeProvider(PasswordItem);
        withNotice.As<ICredentialBrowseNotice>().Setup(n => n.BrowseNotice).Returns("1 item isn't shown.");
        var withoutNotice = MakeProvider(PasswordItem);

        var window = new CredentialPickerDialog([withNotice.Object, withoutNotice.Object]);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        var notice = window.FindControl<TextBlock>("NoticeText")!;
        notice.IsVisible.Should().BeTrue();
        notice.Text.Should().Be("1 item isn't shown.");

        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        await Dispatcher.UIThread.InvokeAsync(() => { });

        notice.IsVisible.Should().BeFalse();
    }

    private static Mock<ICredentialProvider> MakeLookupProvider(bool canList, params CredentialSummary[] found)
    {
        var provider = MakeProvider(PasswordItem);
        var lookup = provider.As<ICredentialLookup>();
        lookup.Setup(l => l.CanListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(canList);
        lookup.Setup(l => l.ListingHint).Returns("Turn listing on.");
        lookup.Setup(l => l.LookUpAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<CredentialSummary>)found);
        return provider;
    }

    private static async Task<CredentialPickerDialog> PickerAsync(Mock<ICredentialProvider> provider, string? address)
    {
        var window = new CredentialPickerDialog([provider.Object], address: address);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        return window;
    }

    /// <summary>Issue #646: a store that can't be listed is asked for the connection's address.</summary>
    [AvaloniaFact]
    public async Task AStoreThatCannotBeListed_IsAskedForTheConnectionsAddress()
    {
        var found = new CredentialSummary { ProviderId = "p", ItemRef = "found", DisplayName = "server" };
        var provider = MakeLookupProvider(canList: false, found);

        var window = await PickerAsync(provider, "ssh://host:22");

        VisibleItems(window).Should().ContainSingle().Which.ItemRef.Should().Be("found");
        window.FindControl<TextBlock>("NoticeText")!.Text.Should().Be("Showing the entries for ssh://host:22.");
        provider.As<ICredentialLookup>().Verify(l => l.LookUpAsync("ssh://host:22", It.IsAny<CancellationToken>()));
        provider.Verify(p => p.BrowseAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task ALookupThatFindsNothing_NamesTheAddress()
    {
        var window = await PickerAsync(MakeLookupProvider(canList: false), "ssh://host:22");

        window.FindControl<TextBlock>("StatusText")!.Text.Should().Be("No entries found for ssh://host:22.");
    }

    [AvaloniaFact]
    public async Task AStoreThatCannotBeListed_WithNoAddress_SaysWhatToTurnOn()
    {
        var provider = MakeLookupProvider(canList: false);

        var window = await PickerAsync(provider, address: null);

        window.FindControl<TextBlock>("StatusText")!.Text.Should()
            .Be("Test Provider can't list its entries, and there's no address to look up. Turn listing on.");
        provider.As<ICredentialLookup>().Verify(
            l => l.LookUpAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task AStoreThatCanBeListedNow_IsListed()
    {
        var window = await PickerAsync(MakeLookupProvider(canList: true), "ssh://host:22");

        VisibleItems(window).Should().ContainSingle().Which.ItemRef.Should().Be("pw");
        window.FindControl<TextBlock>("NoticeText")!.IsVisible.Should().BeFalse();
    }

    /// <summary>Issue #646: an entry the vault says can't be used is listed with the reason, and can't be picked.</summary>
    [AvaloniaFact]
    public async Task AnUnavailableEntry_IsListedButCannotBePicked()
    {
        var blocked = new CredentialSummary { ProviderId = "p", ItemRef = "no-url", DisplayName = "server", UnavailableReason = "Add a URL first." };
        var window = new CredentialPickerDialog([MakeProvider(blocked, PasswordItem).Object]);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        var list = window.FindControl<ListBox>("ItemsList")!;
        var select = window.FindControl<Button>("SelectButton")!;

        list.SelectedItem = blocked;
        select.IsEnabled.Should().BeFalse();

        list.SelectedItem = PasswordItem;
        select.IsEnabled.Should().BeTrue();
    }

    /// <summary>
    /// Issue #200: LoadItemsAsync runs from an async void SelectionChanged handler, so a BrowseAsync
    /// exception used to reach the UI thread unhandled and terminate the whole app. It should land in
    /// the dialog's status text instead.
    /// </summary>
    [AvaloniaFact]
    public async Task BrowseAsyncThrowing_ShowsTheErrorInTheDialog_InsteadOfCrashing()
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.DisplayName).Returns("Test Provider");
        provider.Setup(p => p.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Security.Cryptography.CryptographicException("MAC verification failed."));

        var window = new CredentialPickerDialog([provider.Object]);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        window.FindControl<TextBlock>("StatusText")!.Text.Should()
            .Be("Couldn't load entries from Test Provider: MAC verification failed.");
        window.FindControl<ListBox>("ItemsList")!.ItemsSource.Should().BeNull();
    }

    /// <summary>
    /// Issue #660: every Browse Vault row's automation peer must carry the entry's name, whatever distinguishes
    /// similar entries (username, SSH key + fingerprint, location), and why a greyed-out entry can't be picked —
    /// never the CLR type name (<c>PolyTerm.Engine.CredentialSummary</c>) or an opaque provider reference.
    /// </summary>
    [AvaloniaFact]
    public async Task RowAccessibleNames_DescribeEntriesAndUnavailability_NeverTypeNameOrSecrets()
    {
        ThemeTestHost.FluentApp();
        var normal = new CredentialSummary
        {
            ProviderId = "bitwarden",
            ItemRef = "secret-opaque-ref-1",
            DisplayName = "prod-server",
            Username = "root",
            Location = "My vault › Servers",
        };
        var minimal = new CredentialSummary
        {
            ProviderId = "bitwarden",
            ItemRef = "secret-opaque-ref-2",
            DisplayName = "bare-server",
        };
        var sshKey = new CredentialSummary
        {
            ProviderId = "bitwarden",
            ItemRef = "secret-opaque-ref-3",
            DisplayName = "deploy key",
            Kind = CredentialKind.SshKey,
            KeyFingerprint = "SHA256:abc123",
            Location = "My vault › Keys",
        };
        var unavailable = new CredentialSummary
        {
            ProviderId = "keepassxc",
            ItemRef = "secret-opaque-ref-4",
            DisplayName = "db-host",
            Username = "admin",
            UnavailableReason = "Add a URL to this entry in KeePassXC to use it.",
        };

        var window = new CredentialPickerDialog([MakeProvider(normal, minimal, sshKey, unavailable).Object], includeSshKeys: true);
        window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var list = window.FindControl<ListBox>("ItemsList")!;
            var rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            rows.Should().HaveCount(4);

            var names = rows.Select(r => ControlAutomationPeer.CreatePeerForElement(r).GetName()).ToList();
            names.Should().Equal(
                "prod-server, root, My vault › Servers",
                "bare-server",
                "deploy key, SSH key, SHA256:abc123, My vault › Keys",
                "db-host, admin, Unavailable: Add a URL to this entry in KeePassXC to use it.");

            names.Should().OnlyContain(n =>
                !string.IsNullOrWhiteSpace(n)
                && !n!.Contains("CredentialSummary", StringComparison.Ordinal)
                && !n.Contains("PolyTerm.", StringComparison.Ordinal)
                && !n.Contains("secret-opaque-ref", StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
        }
    }
}
