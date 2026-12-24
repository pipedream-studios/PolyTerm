using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Default tab groups on connections (issue #724): the list of groups in settings, the group names in saved
/// connections, and which group a connection's tab opens in.
/// </summary>
public sealed class SavedTabGroupsTests
{
    private sealed class NoComPorts : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>Hands out copies, as the real store does.</summary>
    private sealed class Store(params ConnectionProfile[] profiles) : IProfileStore
    {
        private readonly Dictionary<Guid, ConnectionProfile> _saved = profiles.ToDictionary(p => p.Id, p => p.Clone());

        public bool CanRead { get; set; } = true;
        public HashSet<string> Unsavable { get; } = [];
        public int Saves { get; private set; }

        public ConnectionProfile this[string name] => _saved.Values.Single(p => p.Name == name);

        /// <summary>What reading every connection waits for.</summary>
        public Task Reading { get; set; } = Task.CompletedTask;

        public async Task<IReadOnlyList<ConnectionProfile>> GetAllAsync(CancellationToken ct = default)
        {
            await Reading;
            return CanRead ? [.. _saved.Values.Select(p => p.Clone())] : throw new IOException("disk gone");
        }

        public Task<ConnectionProfile?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(_saved.GetValueOrDefault(id)?.Clone());

        public Task<ConnectionProfile> ResolveAsync(Guid id, CancellationToken ct = default) => Task.FromResult(_saved[id].Clone());

        public Task<ConnectionProfile> SaveAsync(ConnectionProfile profile, CancellationToken ct = default)
        {
            if (Unsavable.Contains(profile.Name)) return Task.FromException<ConnectionProfile>(new IOException("disk full"));
            Saves++;
            _saved[profile.Id] = profile.Clone();
            return Task.FromResult(profile);
        }

        public Task DeleteAsync(Guid id, CancellationToken ct = default)
        {
            _saved.Remove(id);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ConnectionProfile>> GetChildrenAsync(Guid? parentId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectionProfile>>([.. _saved.Values.Where(p => p.ParentId == parentId)]);
    }

    /// <summary>One run of the app over <paramref name="store"/> and <paramref name="settings"/>.</summary>
    private sealed class Run
    {
        private readonly Mock<ISessionManager> _sessions = new();

        public Run(Store store, AppSettings settings)
        {
            var registry = new Mock<IProtocolRegistry>();
            var ssh = Mock.Of<IProtocolDescriptor>(d => d.Id == "ssh" && d.DisplayName == "SSH" && d.DefaultPort == 22);
            string? reason = null;
            Mock.Get(ssh).Setup(d => d.IsAvailable(out reason)).Returns(true);
            registry.Setup(r => r.All).Returns([ssh]);
            Store    = store;
            Registry = registry.Object;
            _sessions.Setup(s => s.ActiveSessions).Returns([]);
            Tree = new ConnectionTreeViewModel(store, _sessions.Object, Registry, new NoComPorts());
            Vm   = new MainViewModel(_sessions.Object, Tree, groupStore: new TabGroupStore(settings, () => { }));
        }

        public Store Store { get; }
        public IProtocolRegistry Registry { get; }
        public ConnectionTreeViewModel Tree { get; }
        public MainViewModel Vm { get; }
        public IEnumerable<string> Known => Vm.Groups.All.Select(g => $"{g.Name} {g.Color}");

        /// <summary>Waits for the saved connections to have been read or updated, and for the tree to show them.</summary>
        public async Task SettleAsync()
        {
            await Vm.SavedGroups.Work;
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>Opens a tab as the engine does, whoever asked for it: from the connection as it is stored.</summary>
        public async Task<SessionTabViewModel> OpenAsync(string name) => Opened(await Store.ResolveAsync(Store[name].Id));

        public SessionTabViewModel Opened(ConnectionProfile profile)
        {
            var id = Guid.NewGuid();
            var session = Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile
                && s.State == SessionState.Connected && s.Terminal == Mock.Of<ITerminalChannel>());
            _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = session, IsSaved = true });
            Dispatcher.UIThread.RunJobs();
            return Vm.Tabs.Single(t => t.SessionId == id);
        }

        public ConnectionNodeViewModel Node(string name) => Tree.RootNodes.Single(n => n.Name == name);

        public NewConnectionViewModel Editor(ConnectionProfile? existing = null) =>
            new(Store, Tree, Registry, existing, credentialProviders: [], tabGroups: Vm.Groups);
    }

    private static ConnectionProfile Connection(string name, string? group = null)
    {
        var profile = new ConnectionProfile { Name = name, ProtocolId = "ssh", Host = "host.example.com", Port = 22 };
        profile.Settings["tabColor"] = JsonSerializer.SerializeToElement("Blue");
        profile.Settings.SetTabGroup(group);
        return profile;
    }

    private static AppSettings Settings(string tabGroups) =>
        JsonSerializer.Deserialize<AppSettings>($$"""{"terminalFontSize": 17, "tabGroups": {{tabGroups}}}""")!;

    private static string? GroupOf(Store store, string name) => store[name].Settings.GetTabGroup();

    // ─── The list in settings ──────────────────────────────────────────────

    [Theory]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("\"prod\"")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""[1, null, "x", {}, {"name": 4}, {"name": "  "}]""")]
    public void AListThatCantBeRead_GivesNoGroups_AndLeavesTheOtherSettings(string json)
    {
        var settings = Settings(json);

        new TabGroupStore(settings, () => { }).Load().Should().BeEmpty();
        settings.TerminalFontSize.Should().Be(17);
    }

    [Fact]
    public void EntriesThatCantBeRead_AreWrittenBack()
    {
        var settings = Settings("""[{"shape": "new"}, {"name": " prod ", "color": "red"}, {"name": "odd", "color": "Chartreuse"}]""");
        var saves = 0;
        var store = new TabGroupStore(settings, () => saves++);

        store.Load().Should().Equal(("prod", "red"), ("odd", "Chartreuse"));
        store.Save([("live", "Pink")]);

        saves.Should().Be(1);
        settings.TabGroups!.Value.GetRawText().Should().Be("""[{"name":"live","color":"Pink"},{"shape":"new"}]""");
    }

    [AvaloniaFact]
    public async Task Groups_ComeBackInTheNextRun_AsTheyWereLeft()
    {
        var settings = new AppSettings();
        var store = new Store(Connection("web", "prod"), Connection("db", "staging"));
        var first = new Run(store, settings);
        await first.SettleAsync();
        first.Vm.Groups.GetOrCreate("prod", "Pink").Color = "Red";
        first.Vm.Groups.GetOrCreate("staging", "Teal");
        first.Vm.Groups.GetOrCreate("unused", "Green");

        var second = new Run(store, settings);
        second.Known.Should().Equal("prod Red", "staging Teal", "unused Green");
        await second.SettleAsync();

        second.Known.Should().Equal(["prod Red", "staging Teal"], "no connection uses the other one");
        new TabGroupStore(settings, () => { }).Load().Should().HaveCount(2);
    }

    [AvaloniaFact]
    public async Task UnusedGroups_Stay_WhenTheConnectionsCantBeRead_OrATabIsInOne()
    {
        var settings = Settings("""[{"name": "a", "color": "Red"}, {"name": "b", "color": "Teal"}]""");
        var unreadable = new Run(new Store { CanRead = false }, settings);
        await unreadable.SettleAsync();
        unreadable.Known.Should().Equal("a Red", "b Teal");

        var read = new TaskCompletionSource();
        var run = new Run(new Store { Reading = read.Task }, Settings("""[{"name": "a", "color": "Red"}, {"name": "b", "color": "Pink"}]"""));
        run.Opened(Connection("x", "b"));
        read.SetResult();
        await run.SettleAsync();
        run.Known.Should().Equal("b Pink");
    }

    // ─── Opening ───────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task OpeningAConnection_PutsItsTabInItsGroup_NextToTheOthers()
    {
        var run = new Run(new Store(Connection("web", "PROD"), Connection("db", "prod"), Connection("new", "fresh"), Connection("none")),
            Settings("""[{"name": "prod", "color": "Red"}]"""));
        await run.SettleAsync();

        await run.OpenAsync("web");
        await run.OpenAsync("none");
        await run.OpenAsync("db");
        await run.OpenAsync("new");

        run.Vm.Tabs.Select(t => $"{t.Profile.Name}:{t.Group?.Name}").Should().Equal("web:prod", "db:prod", "none:", "new:fresh");
        run.Vm.Tabs[0].Group!.Color.Should().Be("Red");
        run.Vm.Tabs[3].Group!.Color.Should().NotBe("Red", "a group that isn't known gets a colour no other has");
        run.Vm.ActiveTab!.Profile.Name.Should().Be("new");
    }

    [AvaloniaFact]
    public async Task ChangingAnOpenTabsGroup_LeavesTheConnectionAlone()
    {
        var store = new Store(Connection("web", "prod"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();
        var tab = await run.OpenAsync("web");

        run.Vm.Groups.SetGroup(tab, run.Vm.Groups.GetOrCreate("other"));
        run.Vm.Groups.SetGroup(tab, null);
        await run.SettleAsync();

        store.Saves.Should().Be(0);
        GroupOf(store, "web").Should().Be("prod");
    }

    // ─── Renaming and ungrouping ───────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renaming_UpdatesTheConnections_AndNothingElseInThem(bool intoAnother)
    {
        var store = new Store(Connection("web", "Prod"), Connection("db", "prod"), Connection("other", "staging"), Connection("none"));
        var settings = new AppSettings();
        var run = new Run(store, settings);
        await run.SettleAsync();
        var opening = store["web"].Clone();
        var prod = run.Vm.Groups.GetOrCreate("prod");
        if (intoAnother) run.Vm.Groups.GetOrCreate("Live");

        run.Vm.Groups.Rename(prod, intoAnother ? "live" : "Live");
        run.Node("web").Profile.Settings.GetTabGroup().Should().Be("Live", "Edit and Duplicate use the tree's copy straight away");
        await run.SettleAsync();

        foreach (var name in new[] { "web", "db" })
        {
            GroupOf(store, name).Should().Be("Live");
            store[name].Settings["tabColor"].GetString().Should().Be("Blue");
            store[name].Host.Should().Be("host.example.com");
        }
        GroupOf(store, "other").Should().Be("staging");
        GroupOf(store, "none").Should().BeNull();
        store.Saves.Should().Be(2);
        run.Node("db").Profile.Settings.GetTabGroup().Should().Be("Live");
        new TabGroupStore(settings, () => { }).Load().Select(g => g.Name).Should().Equal("Live");

        run.Opened(opening).Group!.Name.Should().Be("Live", "it was connecting while the group was renamed");
        run.Known.Should().ContainSingle();
    }

    [AvaloniaFact]
    public async Task RenamingTwiceInARow_EndsAtTheLastName()
    {
        var store = new Store(Connection("web", "a"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();
        var opening = store["web"].Clone();
        var group = run.Vm.Groups.GetOrCreate("a");

        run.Vm.Groups.Rename(group, "b");
        run.Vm.Groups.Rename(group, "c");
        await run.SettleAsync();

        GroupOf(store, "web").Should().Be("c");
        run.Opened(opening).Group.Should().BeSameAs(group);

        run.Vm.Groups.GetOrCreate("a").Should().NotBeSameAs(group, "asked for by name, an old name is free again");
        run.Opened(opening).Group!.Name.Should().Be("a");
    }

    [AvaloniaFact]
    public async Task AConnectionThatCantBeSaved_IsNamed_AndTheOthersAreRenamed()
    {
        var store = new Store(Connection("web", "prod"), Connection("db", "prod")) { Unsavable = { "web" } };
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();

        run.Vm.Groups.Rename(run.Vm.Groups.GetOrCreate("prod"), "live");
        await run.SettleAsync();

        GroupOf(store, "web").Should().Be("prod");
        GroupOf(store, "db").Should().Be("live");
        run.Vm.ConnectionError.Should().Contain("live").And.Contain("web").And.Contain("disk full").And.NotContain("db");
        (await run.OpenAsync("web")).Group!.Name.Should().Be("live", "in this run it still finds the renamed group");
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnOldNameThatConnectionsStillHave_KeepsItsColourForTheNextRun(bool intoAnother, bool unreadable)
    {
        var settings = Settings("""[{"name": "dr", "color": "Purple"}, {"name": "live", "color": "Red"}]""");
        var store = new Store(Connection("web", "dr"), Connection("db", "live"));
        var run = new Run(store, settings);
        await run.SettleAsync();
        if (unreadable) store.CanRead = false;
        else store.Unsavable.Add("web");

        run.Vm.Groups.Rename(run.Vm.Groups.Find("dr")!, intoAnother ? "live" : "backup");
        await run.SettleAsync();
        run.Known.Should().Equal(intoAnother ? ["live Red"] : ["backup Purple", "live Red"]);
        (await run.OpenAsync("web")).Group!.Name.Should().Be(intoAnother ? "live" : "backup");
        run.Vm.Groups.Find("live")!.Color = "Pink";

        store.CanRead = true;
        store.Unsavable.Clear();
        var next = new Run(store, settings);
        await next.SettleAsync();
        next.Known.Should().BeEquivalentTo("dr Purple", "live Pink");

        // Once the connection can be saved, the old name goes.
        next.Vm.Groups.Rename(next.Vm.Groups.Find("dr")!, "backup");
        await next.SettleAsync();
        GroupOf(store, "web").Should().Be("backup");
        new TabGroupStore(settings, () => { }).Load().Should().BeEquivalentTo([("backup", "Purple"), ("live", "Pink")]);
    }

    [AvaloniaFact]
    public async Task QuittingWhileTheConnectionsAreBeingRenamed_KeepsTheOldNamesColour()
    {
        var settings = Settings("""[{"name": "dr", "color": "Purple"}]""");
        var store = new Store(Connection("web", "dr"));
        var run = new Run(store, settings);
        await run.SettleAsync();
        var reading = new TaskCompletionSource();
        store.Reading = reading.Task;

        run.Vm.Groups.Rename(run.Vm.Groups.Find("dr")!, "backup");

        new TabGroupStore(settings, () => { }).Load().Should().Equal(("backup", "Purple"), ("dr", "Purple"));
        reading.SetResult();
        await run.SettleAsync();
        new TabGroupStore(settings, () => { }).Load().Should().Equal(("backup", "Purple"));
    }

    [AvaloniaFact]
    public async Task AColourThisBuildDoesntHave_IsKept_UntilAnotherIsChosen()
    {
        var settings = Settings("""[{"name": "odd", "color": "Chartreuse"}]""");
        var run = new Run(new Store(Connection("web", "odd")), settings);
        await run.SettleAsync();
        var odd = run.Vm.Groups.Find("odd")!;
        TabColors.All.Should().Contain(odd.Color);

        run.Vm.Groups.Rename(odd, "stranger");
        await run.SettleAsync();
        new TabGroupStore(settings, () => { }).Load().Should().Equal(("stranger", "Chartreuse"));

        odd.Color = "Red";
        new TabGroupStore(settings, () => { }).Load().Should().Equal(("stranger", "Red"));
    }

    [AvaloniaFact]
    public async Task ConnectionsThatCantBeRead_AreReported()
    {
        var store = new Store(Connection("web", "prod"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();
        store.CanRead = false;

        run.Vm.Groups.Rename(run.Vm.Groups.GetOrCreate("prod"), "live");
        await run.SettleAsync();

        run.Vm.ConnectionError.Should().Contain("disk gone");
    }

    [AvaloniaFact]
    public async Task Ungrouping_KeepsAGroupThatAConnectionUses()
    {
        var run = new Run(new Store(Connection("web", "PROD")), new AppSettings());
        await run.SettleAsync();
        var prod = run.Vm.Groups.GetOrCreate("prod", "Red");
        var spare = run.Vm.Groups.GetOrCreate("spare", "Teal");
        var tab = await run.OpenAsync("web");
        tab.Group.Should().BeSameAs(prod);

        run.Vm.Groups.Ungroup(prod);
        run.Vm.Groups.Ungroup(spare);

        tab.Group.Should().BeNull();
        run.Known.Should().Equal("prod Red");
        (await run.OpenAsync("web")).Group.Should().BeSameAs(prod);
    }

    // ─── The connection dialog and the tree ────────────────────────────────

    [AvaloniaFact]
    public async Task TheDialog_OffersTheGroups_AndSavesTheChoice()
    {
        var store = new Store(Connection("web", "PROD"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();
        run.Vm.Groups.GetOrCreate("staging");
        run.Vm.Groups.GetOrCreate("prod");

        var editor = run.Editor(run.Node("web").Profile);
        editor.TabGroupOptions.Select(o => o.Label).Should().Equal("None", "prod", "staging", "New Group…");
        editor.SelectedTabGroup.Label.Should().Be("prod");
        editor.TabGroupOptions.Should().Contain(editor.SelectedTabGroup);
        editor.IsNewTabGroup.Should().BeFalse();

        editor.SelectedTabGroup = editor.TabGroupOptions[2];
        await SaveAsync(editor);
        GroupOf(store, "web").Should().Be("staging");

        editor.SelectedTabGroup = editor.TabGroupOptions[0];
        await SaveAsync(editor);
        store["web"].Settings.Should().NotContainKey("tabGroup");
    }

    [AvaloniaTheory]
    [InlineData(" fresh ", "fresh")]
    [InlineData("PROD", "prod")]
    [InlineData("  ", null)]
    public async Task TheDialog_MakesANewGroup_OrUsesTheOneByThatName(string typed, string? saved)
    {
        var store = new Store();
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();
        run.Vm.Groups.GetOrCreate("prod");
        var editor = run.Editor();
        editor.Name = "web";
        editor.Host = "host.example.com";

        editor.SelectedTabGroup = editor.TabGroupOptions[^1];
        editor.IsNewTabGroup.Should().BeTrue();
        editor.NewTabGroupName = typed;
        await SaveAsync(editor);

        GroupOf(store, "web").Should().Be(saved);
        run.Vm.Groups.All.Select(g => g.Name).Should().Equal(saved == "fresh" ? ["prod", "fresh"] : ["prod"]);
    }

    [AvaloniaFact]
    public async Task TheDialog_KeepsAGroupThatIsntKnown()
    {
        var store = new Store(Connection("web", "elsewhere"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();

        var editor = run.Editor(run.Node("web").Profile);
        editor.SelectedTabGroup.Label.Should().Be("elsewhere");
        await SaveAsync(editor);

        GroupOf(store, "web").Should().Be("elsewhere");
    }

    [AvaloniaFact]
    public async Task Duplicating_KeepsTheGroup_EvenOneRenamedAMomentAgo()
    {
        var store = new Store(Connection("web", "prod"));
        var run = new Run(store, new AppSettings());
        await run.SettleAsync();

        run.Vm.Groups.Rename(run.Vm.Groups.GetOrCreate("prod"), "live");
        await run.Tree.DuplicateNodeAsync(run.Node("web").Profile);
        await run.SettleAsync();

        GroupOf(store, "web (copy)").Should().Be("live");
    }

    [AvaloniaFact]
    public void TheDialogsNameBox_ShowsOnlyForANewGroup()
    {
        var run = new Run(new Store(), new AppSettings());
        var editor = run.Editor();
        editor.SelectOrganizationTabCommand.Execute(null);
        var window = new NewConnectionWindow { DataContext = editor };
        window.Show();
        try
        {
            var box = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.TextBox>()
                .Single(t => Avalonia.Automation.AutomationProperties.GetAutomationId(t) == "NewTabGroupNameTextBox");
            box.IsEffectivelyVisible.Should().BeFalse();
            editor.SelectedTabGroup = TabGroupChoice.New;
            Dispatcher.UIThread.RunJobs();
            box.IsEffectivelyVisible.Should().BeTrue();
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task SaveAsync(NewConnectionViewModel editor)
    {
        await editor.SaveCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
    }
}
