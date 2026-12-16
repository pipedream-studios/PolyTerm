using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="ToolbarEditor"/> (issue #454): what editing a toolbar changes, with no window.</summary>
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

    [Fact]
    public void Entries_CarryTheIconAndGlyphOfTheirAction_ForTilesToDraw()
    {
        var editor = Edit();
        var action = _registry.Actions.Single(a => a.Id == "action.connection.new");

        var entry = editor.Current[0];

        entry.IconId.Should().Be(action.IconId).And.NotBeNullOrEmpty();
        entry.Glyph.Should().Be(action.Glyph).And.NotBeNullOrEmpty();
        entry.Compact.Should().Be(action.Compact);
        editor.Current[1].Should().Be(ToolbarEditor.SeparatorEntry);
        editor.Current[1].Glyph.Should().NotBeNullOrEmpty();
        editor.SpacerEntry.Glyph.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void AddAt_PutsAnActionWhereItIsDropped_IncludingFirstAndLast()
    {
        var editor = Edit();
        var first = editor.Available[0];
        var last = editor.Available[1];

        editor.AddAt(first, 0).Should().Be(0);
        editor.AddAt(last, 99).Should().Be(editor.Current.Count - 1);

        editor.Current[0].Should().Be(first);
        editor.Current[^1].Should().Be(last);
        editor.Available.Should().NotContain([first, last]);
        editor.ToItems().Should().HaveCount(Built.Length + 2);
    }

    [Fact]
    public void AddAt_ForAnActionThatIsOnTheToolbarAlready_Throws()
    {
        var editor = Edit();
        var entry = editor.Available[0];
        editor.AddAt(entry, 0);

        var again = () => editor.AddAt(entry, 0);

        again.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AddSeparatorAt_AddsOneWhereItIsDropped()
    {
        var editor = Edit();

        editor.AddSeparatorAt(0).Should().Be(0);
        editor.AddSeparatorAt(99).Should().Be(editor.Current.Count - 1);

        editor.ToItems().Should().Equal([Sep, .. Built, Sep]);
    }

    [Fact]
    public void AddSpacerAt_AddsTheOneSpacer_AndASecondIsRefused()
    {
        var editor = Edit(["action.connection.new", "action.app.exit"]);
        editor.CanAddSpacer.Should().BeTrue();

        editor.AddSpacerAt(1).Should().Be(1);

        editor.ToItems().Should().Equal("action.connection.new", Spacer, "action.app.exit");
        editor.CanAddSpacer.Should().BeFalse();
        editor.AddSpacerAt(0).Should().Be(-1);
        editor.ToItems().Should().Equal("action.connection.new", Spacer, "action.app.exit");
    }

    [Theory]
    [InlineData(0, 3, 2)]   // later: into the gap before item 3, so it ends at 2
    [InlineData(3, 0, 0)]   // earlier
    [InlineData(1, 1, 1)]   // either gap beside itself changes nothing
    [InlineData(1, 2, 1)]
    [InlineData(0, 5, 4)]   // the gap at the end
    [InlineData(4, 0, 0)]   // the last item to the front
    public void MoveToGap_MovesIntoTheGapBeforeTheItemThatIsThere(int from, int gap, int expected)
    {
        var editor = Edit();
        var moved = editor.Current[from];

        editor.MoveToGap(from, gap).Should().Be(expected);

        editor.Current[expected].Should().Be(moved);
        editor.Current.Should().HaveCount(Built.Length);
    }

    [Fact]
    public void MoveToGap_ForAnItemThatIsNotThere_ChangesNothing()
    {
        var editor = Edit();

        editor.MoveToGap(-1, 0).Should().Be(-1);
        editor.MoveToGap(Built.Length, 0).Should().Be(Built.Length);

        editor.ToItems().Should().Equal(Built);
    }

    [Fact]
    public void RemovingTheSpacer_AllowsAnotherToBeDropped()
    {
        var editor = Edit();
        editor.Remove(Array.IndexOf(Built, Spacer));
        editor.CanAddSpacer.Should().BeTrue();

        editor.AddSpacerAt(0).Should().Be(0);

        editor.Current[0].IsSpacer.Should().BeTrue();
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

    /// <summary>The actions Customise offers for the main toolbar: its own, but not the ones marked <see cref="UiAction.OfferedOnToolbar"/> = false.</summary>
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
        Edit(options: new ToolbarOptions(Spacing: ToolbarSpacing.Roomy)).IsDefault.Should().BeFalse();
        Edit(["action.app.exit"]).IsDefault.Should().BeFalse();
    }

    [Fact]
    public void ResetToDefault_PutsBackTheBuiltInItems_AndTheLook()
    {
        var editor = Edit(["action.app.exit"], new ToolbarOptions(false, ToolbarIconSize.Small, ToolbarSpacing.Compact));

        editor.ResetToDefault();

        editor.IsDefault.Should().BeTrue();
        editor.ToItems().Should().Equal(Built);
        editor.ShowLabels.Should().BeTrue();
        editor.IconSize.Should().Be(ToolbarIconSize.Normal);
        editor.Spacing.Should().Be(ToolbarSpacing.Normal);
        editor.Available.Should().NotContain(e => Built.Contains(e.Id));
    }

    [Fact]
    public void TheLook_IsWhatTheEditorWasGiven_AndWhatItIsChangedTo()
    {
        var editor = Edit(options: new ToolbarOptions(false, ToolbarIconSize.Small, ToolbarSpacing.Compact));

        editor.Options.Should().Be(new ToolbarOptions(false, ToolbarIconSize.Small, ToolbarSpacing.Compact));

        editor.ShowLabels = true;
        editor.IconSize = ToolbarIconSize.Large;
        editor.Spacing = ToolbarSpacing.Roomy;

        editor.Options.Should().Be(new ToolbarOptions(true, ToolbarIconSize.Large, ToolbarSpacing.Roomy));
    }

    [Fact]
    public void EveryOfferedAction_CanBeOnTheToolbarAtOnce_AndDrawsOnce()
    {
        var editor = Edit([]);
        foreach (var entry in editor.Available.Where(e => !e.IsParameterisedTemplate).ToList())
            editor.Add(entry);

        editor.Available.Should().OnlyContain(e => e.IsParameterisedTemplate);
        using var layout = ToolbarLayout.Build(_registry, editor.ToItems());
        var plainOffered = _registry.Actions.Where(a => a.OfferedOnToolbar && a.Toolbar == ToolbarLayoutStore.Main && !a.IsParameterised).Select(a => a.Id);
        layout.Left.OfType<UiAction>().Select(a => a.Id).Should().BeEquivalentTo(plainOffered);
    }

    // ---- The chosen item (issue #477) ----

    [Fact]
    public void Chosen_IsNone_AtFirst_AndAfterReset()
    {
        var editor = Edit();
        editor.Chosen.Should().Be(-1);

        editor.Chosen = 2;
        editor.ResetToDefault();

        editor.Chosen.Should().Be(-1);
    }

    [Fact]
    public void AddAfterChosen_WithNoneChosen_AddsAtTheEnd_AndChoosesIt()
    {
        var editor = Edit();
        var entry = editor.Available[0];

        editor.AddAfterChosen(entry).Should().Be(Built.Length);

        editor.Current[^1].Should().Be(entry);
        editor.Chosen.Should().Be(Built.Length);
    }

    [Fact]
    public void AddAfterChosen_AddsAfterTheChosenItem_SoAddingAgainGoesAfterThat()
    {
        var editor = Edit();
        editor.Chosen = 0;
        var first = editor.Available[0];
        var second = editor.Available[1];

        editor.AddAfterChosen(first).Should().Be(1);
        editor.AddAfterChosen(second).Should().Be(2);
        editor.AddAfterChosen(ToolbarEditor.SeparatorEntry).Should().Be(3);

        editor.ToItems().Should().Equal(["action.connection.new", first.Id, second.Id, Sep, .. Built[1..]]);
        editor.Chosen.Should().Be(3);
    }

    [Fact]
    public void AddAfterChosen_RefusesASecondSpacer_AndLeavesTheChoiceAlone()
    {
        var editor = Edit();
        editor.Chosen = 1;

        editor.AddAfterChosen(editor.SpacerEntry).Should().Be(-1);

        editor.ToItems().Should().Equal(Built);
        editor.Chosen.Should().Be(1);
    }

    [Fact]
    public void AddAfterChosen_AddsTheSpacer_WhenThereIsNone()
    {
        var editor = Edit(["action.connection.new", "action.app.exit"]);
        editor.Chosen = 0;

        editor.AddAfterChosen(editor.SpacerEntry).Should().Be(1);

        editor.ToItems().Should().Equal("action.connection.new", Spacer, "action.app.exit");
    }

    [Fact]
    public void Chosen_FollowsItsItem_WhenItIsMoved_AndWhenOthersMovePastIt()
    {
        var editor = Edit();
        editor.Chosen = 2;                       // action.macros.manage

        editor.MoveUp(2);
        editor.Chosen.Should().Be(1);

        editor.MoveToGap(3, 0);                  // the spacer goes before it
        editor.Chosen.Should().Be(2);
        editor.Current[editor.Chosen].Id.Should().Be("action.macros.manage");

        editor.MoveToGap(0, editor.Current.Count); // the spacer goes past it, to the end
        editor.Current[editor.Chosen].Id.Should().Be("action.macros.manage");
    }

    [Fact]
    public void Chosen_FollowsItsItem_WhenSomethingIsDroppedBeforeIt()
    {
        var editor = Edit();
        editor.Chosen = 2;

        editor.AddAt(editor.Available[0], 0);

        editor.Chosen.Should().Be(3);
        editor.Current[3].Id.Should().Be("action.macros.manage");
    }

    [Fact]
    public void Remove_OfTheChosenItem_ChoosesTheOneThatTakesItsPlace_OrTheLast()
    {
        var editor = Edit();
        editor.Chosen = 2;

        editor.Remove(2);
        editor.Chosen.Should().Be(2);
        editor.Current[2].Id.Should().Be(Spacer);

        editor.Chosen = editor.Current.Count - 1;
        editor.Remove(editor.Current.Count - 1);
        editor.Chosen.Should().Be(editor.Current.Count - 1);

        while (editor.Current.Count > 0) editor.Remove(editor.Chosen);
        editor.Chosen.Should().Be(-1);
    }

    [Fact]
    public void Remove_BeforeTheChosenItem_KeepsItChosen()
    {
        var editor = Edit();
        editor.Chosen = 4;

        editor.Remove(0);

        editor.Chosen.Should().Be(3);
        editor.Current[3].Id.Should().Be("action.app.exit");
    }
}
