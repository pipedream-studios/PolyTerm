using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="ToolbarEditor"/> (issue #454): what the Customise toolbar dialog edits, with no window.</summary>
public sealed class ToolbarEditorTests : IDisposable
{
    private const string Sep = ToolbarLayout.Separator;
    private const string Spacer = ToolbarLayout.Spacer;
    private static readonly string[] Built = ["action.connection.new", Sep, "action.macros.manage", Spacer, "action.app.exit"];

    private readonly ActionTestHost _host = new();
    private readonly ActionRegistry _registry;

    public ToolbarEditorTests() => _registry = new ActionRegistry(ActionTestHost.MakeViewModel(), _host.Handlers);

    public void Dispose() => _host.Dispose();

    private ToolbarEditor Edit(string[]? items = null, ToolbarOptions? options = null) =>
        new(_registry, items ?? Built, options ?? ToolbarOptions.Default, Built);

    private static ToolbarEntry Find(ToolbarEditor editor, string id) => editor.Available.Single(e => e.Id == id);

    // SPIKE #473
    [Fact]
    public void AddAt_PutsAnActionWhereItIsDropped_IncludingFirst_AndKeepsTheOtherRules()
    {
        var editor = Edit();
        var entry = editor.Available[0];

        editor.AddAt(entry, 0).Should().Be(0);
        editor.Current[0].Should().Be(entry);
        editor.Available.Should().NotContain(entry);

        var other = editor.Available[0];
        editor.AddAt(other, 99).Should().Be(editor.Current.Count - 1);
        editor.Current[^1].Should().Be(other);
        editor.CanAddSpacer.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 3, 2)]   // down: dropped in the gap before item 3, so it ends at 2
    [InlineData(3, 0, 0)]   // up
    [InlineData(1, 1, 1)]   // the gap either side of itself changes nothing
    [InlineData(1, 2, 1)]
    [InlineData(0, 5, 4)]   // the last gap
    public void MoveToGap_MovesToTheGapBeforeTheNamedItem(int from, int gap, int expected)
    {
        var editor = Edit();
        var moved = editor.Current[from];

        editor.MoveToGap(from, gap).Should().Be(expected);
        editor.Current[expected].Should().Be(moved);
        editor.Current.Count.Should().Be(Built.Length);
    }

    [Fact]
    public void TheCurrentList_IsTheItems_AndTheAvailableListIsTheOtherActions()
    {
        var editor = Edit();

        editor.ToItems().Should().Equal(Built);
        editor.Current.Select(e => e.Title).Should().Equal("New", "Separator", "Macros", "Spacer", "Exit");
        editor.Available.Select(e => e.Id).Should().Equal(
            Offered.Except(Built.Where(i => i.StartsWith("action.", StringComparison.Ordinal))));
        editor.Available.Should().NotContain(e => e.Id == "action.connection.new");
    }

    /// <summary>The actions the main toolbar's dialog offers: its own, but not the ones marked <see cref="UiAction.OfferedOnToolbar"/> = false.</summary>
    private IEnumerable<string> Offered =>
        _registry.Actions.Where(a => a.OfferedOnToolbar && a.Toolbar == ToolbarLayoutStore.Main).Select(a => a.Id);

    [Fact]
    public void SettingsLikeTheMcpPolicyAndTheThemeChoice_AreNotOffered_ButStayInThePalette()
    {
        var editor = Edit([]);

        editor.Available.Select(e => e.Id).Should().NotContain(
            ["action.mcp.policyPrompt", "action.mcp.policyAllow", "action.mcp.policyDeny", "action.mcp.rateLimit",
             "action.theme.dark", "action.theme.light", "action.theme.system", "action.tab.close",
             "action.recording.toggle"]);
        _registry.PaletteCommands().Select(c => c.Title).Should().Contain("MCP Approval Policy: Allow");
    }

    [Fact]
    public void AnActionThatIsNotOffered_ButIsOnASavedLayout_StaysUntilRemoved_AndIsNotOfferedBack()
    {
        var editor = Edit(["action.mcp.policyAllow", "action.app.exit"]);

        editor.Current[0].Title.Should().Be("MCP Allow");
        editor.ToItems().Should().Equal("action.mcp.policyAllow", "action.app.exit");

        editor.Remove(0);

        editor.Available.Should().NotContain(e => e.Id == "action.mcp.policyAllow");
    }

    [Fact]
    public void AnActionAnUpdateAdds_WaitsInTheAvailableList_OfASavedLayout()
    {
        var editor = Edit(["action.connection.new"]);

        editor.Current.Should().ContainSingle();
        editor.Available.Should().Contain(e => e.Id == "action.app.exit");
        editor.Available.Should().Contain(e => e.Id == "action.broadcast.toggle");
    }

    [Fact]
    public void Add_PutsTheActionAfterTheSelection_AndOffTheAvailableList()
    {
        var editor = Edit();
        var broadcast = Find(editor, "action.broadcast.toggle");

        var at = editor.Add(broadcast, after: 0);

        at.Should().Be(1);
        editor.ToItems().Should().Equal("action.connection.new", "action.broadcast.toggle", Sep, "action.macros.manage", Spacer, "action.app.exit");
        editor.Available.Should().NotContain(broadcast);
    }

    [Fact]
    public void Add_WithNothingSelected_GoesAtTheEnd()
    {
        var editor = Edit();

        editor.Add(Find(editor, "action.broadcast.toggle")).Should().Be(5);

        editor.ToItems()[^1].Should().Be("action.broadcast.toggle");
    }

    [Fact]
    public void Remove_ReturnsAnActionToTheAvailableList_AtItsPlaceInTheRegistry()
    {
        var editor = Edit();

        editor.Remove(2);

        editor.ToItems().Should().Equal("action.connection.new", Sep, Spacer, "action.app.exit");
        var ids = editor.Available.Select(e => e.Id).ToList();
        ids.Should().Contain("action.macros.manage");
        ids.Should().Equal(ids.OrderBy(id => _registry.Actions.ToList().FindIndex(a => a.Id == id)));
    }

    [Fact]
    public void RemovingASeparatorOrTheSpacer_AddsNothingToTheAvailableList()
    {
        var editor = Edit();
        var before = editor.Available.Count;

        editor.Remove(1);
        editor.Remove(2);

        editor.Available.Should().HaveCount(before);
        editor.ToItems().Should().Equal("action.connection.new", "action.macros.manage", "action.app.exit");
    }

    [Fact]
    public void Move_ShiftsOnePlace_AndStopsAtTheEnds()
    {
        var editor = Edit();

        editor.MoveDown(0).Should().Be(1);
        editor.MoveUp(0).Should().Be(0, "it is already first");
        editor.MoveDown(4).Should().Be(4, "it is already last");

        editor.ToItems().Should().Equal(Sep, "action.connection.new", "action.macros.manage", Spacer, "action.app.exit");
    }

    [Fact]
    public void ASeparator_CanBeAddedAsOftenAsWanted_ButThereIsOneSpacer()
    {
        var editor = Edit([]);

        editor.AddSeparator().Should().Be(0);
        editor.AddSeparator(0).Should().Be(1);
        editor.CanAddSpacer.Should().BeTrue();
        editor.AddSpacer().Should().Be(2);

        editor.CanAddSpacer.Should().BeFalse();
        editor.AddSpacer().Should().Be(-1);
        editor.ToItems().Should().Equal(Sep, Sep, Spacer);

        editor.Remove(2);
        editor.CanAddSpacer.Should().BeTrue("removing the spacer frees it up");
    }

    [Fact]
    public void AnItemThisBuildDoesNotKnow_StaysOnTheToolbar_AndCanBeMovedAndRemoved()
    {
        var editor = Edit(["action.fromNewerBuild.thing", "action.app.exit"]);

        editor.Current[0].Title.Should().Be("action.fromNewerBuild.thing");
        editor.Current[0].Detail.Should().Contain("Not in this version");
        editor.Available.Should().NotContain(e => e.Id == "action.fromNewerBuild.thing");

        editor.MoveDown(0);
        editor.ToItems().Should().Equal("action.app.exit", "action.fromNewerBuild.thing");

        var before = editor.Available.Count;
        editor.Remove(1);
        editor.ToItems().Should().Equal("action.app.exit");
        editor.Available.Should().HaveCount(before, "there is no action to offer back");
    }

    [Fact]
    public void AnActionNamedTwice_ComesBackOnlyOnceItIsOffEveryPlace()
    {
        var editor = Edit(["action.app.exit", "action.app.exit"]);

        editor.Remove(0);
        editor.Available.Should().NotContain(e => e.Id == "action.app.exit");

        editor.Remove(0);
        editor.Available.Should().ContainSingle(e => e.Id == "action.app.exit");
    }

    [Fact]
    public void IsDefault_NeedsTheBuiltInItems_AndTheDefaultLook()
    {
        Edit().IsDefault.Should().BeTrue();
        Edit(options: new ToolbarOptions(ShowLabels: false)).IsDefault.Should().BeFalse();
        Edit(options: new ToolbarOptions(IconSize: ToolbarIconSize.Large)).IsDefault.Should().BeFalse();
        Edit(["action.app.exit"]).IsDefault.Should().BeFalse();
    }

    [Fact]
    public void ResetToDefault_PutsBackTheBuiltInItems_AndTheLook()
    {
        var editor = Edit(["action.app.exit"], new ToolbarOptions(false, ToolbarIconSize.Small));

        editor.ResetToDefault();

        editor.IsDefault.Should().BeTrue();
        editor.ToItems().Should().Equal(Built);
        editor.ShowLabels.Should().BeTrue();
        editor.IconSize.Should().Be(ToolbarIconSize.Normal);
        editor.Available.Should().NotContain(e => Built.Contains(e.Id));
    }

    [Fact]
    public void TheLook_IsWhatTheEditorWasGiven_AndWhatItIsChangedTo()
    {
        var editor = Edit(options: new ToolbarOptions(false, ToolbarIconSize.Small));

        editor.Options.Should().Be(new ToolbarOptions(false, ToolbarIconSize.Small));

        editor.ShowLabels = true;
        editor.IconSize = ToolbarIconSize.Large;

        editor.Options.Should().Be(new ToolbarOptions(true, ToolbarIconSize.Large));
    }

    [Fact]
    public void EveryOfferedAction_CanBeOnTheToolbarAtOnce_AndDrawsOnce()
    {
        var editor = Edit([]);
        foreach (var entry in editor.Available.ToList()) editor.Add(entry);

        editor.Available.Should().BeEmpty();
        using var layout = ToolbarLayout.Build(_registry, editor.ToItems());
        layout.Left.OfType<UiAction>().Select(a => a.Id).Should().BeEquivalentTo(Offered);
    }
}
