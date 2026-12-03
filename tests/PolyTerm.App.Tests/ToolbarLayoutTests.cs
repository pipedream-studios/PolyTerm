using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="ToolbarLayout"/> (issue #453): which items a list of names turns into, and when separators hide.</summary>
public sealed class ToolbarLayoutTests : IDisposable
{
    private const string Sep = ToolbarLayout.Separator;
    private const string Spacer = ToolbarLayout.Spacer;

    private readonly ActionTestHost _host = new();
    private readonly MainViewModel _viewModel;
    private readonly ActionRegistry _registry;
    private readonly List<SessionTabViewModel> _tabs = [];

    public ToolbarLayoutTests()
    {
        _viewModel = ActionTestHost.MakeViewModel();
        _registry = new ActionRegistry(_viewModel, _host.Handlers);
    }

    public void Dispose()
    {
        foreach (var tab in _tabs) tab.Dispose();
        _host.Dispose();
    }

    private SessionTabViewModel OpenTab()
    {
        var tab = ActionTestHost.MakeTab();
        _tabs.Add(tab);
        _viewModel.Tabs.Add(tab);
        _viewModel.ActiveTab = tab;
        return tab;
    }

    private ToolbarLayout Build(params string[] items) => ToolbarLayout.Build(_registry, items);

    [Fact]
    public void HasSpacer_SaysWhetherTheItemsHaveOne()
    {
        using var with = Build("action.app.exit", Spacer, Spacer);
        using var without = Build("action.app.exit", Sep);

        with.HasSpacer.Should().BeTrue();
        without.HasSpacer.Should().BeFalse();
    }

    /// <summary>An action's ID, or "sep" / "(sep)" for a separator that shows / is hidden.</summary>
    private static string[] Describe(IEnumerable<object> items) => items
        .Select(i => i switch
        {
            UiAction a                       => a.Id,
            ToolbarSeparator { IsVisible: true } => "sep",
            _                                => "(sep)",
        })
        .ToArray();

    [Fact]
    public void UnknownIds_AreLeftOutOfWhatIsShown()
    {
        string[] items = ["action.connection.new", "action.fromNewerBuild.thing", "action.macros.manage"];

        var layout = ToolbarLayout.Build(_registry, items);

        Describe(layout.Left).Should().Equal("action.connection.new", "action.macros.manage");
        items.Should().Equal("action.connection.new", "action.fromNewerBuild.thing", "action.macros.manage");
    }

    [Fact]
    public void EmptyLayout_ShowsNothing()
    {
        var layout = Build();

        layout.Left.Should().BeEmpty();
        layout.Right.Should().BeEmpty();
    }

    [Fact]
    public void LayoutOfOnlyUnknownIdsAndSeparators_ShowsNoButtonsAndNoLines()
    {
        var layout = Build("action.nope", Sep, "action.nopeEither", Sep, Spacer, Sep);

        Describe(layout.Left).Should().Equal("(sep)", "(sep)");
        Describe(layout.Right).Should().Equal("(sep)");
    }

    [Fact]
    public void ActionNamedTwice_ShowsOnlyAtItsFirstPlace()
    {
        var layout = Build("action.connection.new", "action.macros.manage", "action.connection.new", Spacer,
            "action.macros.manage", "action.app.exit");

        Describe(layout.Left).Should().Equal("action.connection.new", "action.macros.manage");
        Describe(layout.Right).Should().Equal("action.app.exit");
    }

    [Fact]
    public void ASecondSpacer_IsIgnored()
    {
        var layout = Build("action.connection.new", Spacer, "action.macros.manage", Spacer, "action.app.exit");

        Describe(layout.Left).Should().Equal("action.connection.new");
        Describe(layout.Right).Should().Equal("action.macros.manage", "action.app.exit");
    }

    [Fact]
    public void ItemsAfterTheSpacer_AreRightAligned_InTheOrderGiven()
    {
        var layout = Build("action.app.exit", "action.connection.new", Spacer, "action.macros.manage", "action.broadcast.toggle");

        Describe(layout.Left).Should().Equal("action.app.exit", "action.connection.new");
        Describe(layout.Right).Should().Equal("action.macros.manage", "action.broadcast.toggle");
    }

    [Fact]
    public void Separators_AtTheEndsOfAGroup_AreHidden()
    {
        var layout = Build(Sep, "action.connection.new", Sep, Spacer, Sep, "action.app.exit", Sep);

        Describe(layout.Left).Should().Equal("(sep)", "action.connection.new", "(sep)");
        Describe(layout.Right).Should().Equal("(sep)", "action.app.exit", "(sep)");
    }

    [Fact]
    public void SeparatorsNextToEachOther_ShowAsOne()
    {
        var layout = Build("action.connection.new", Sep, Sep, Sep, "action.macros.manage");

        Describe(layout.Left).Should().Equal("action.connection.new", "sep", "(sep)", "(sep)", "action.macros.manage");
    }

    [Fact]
    public void SeparatorWithOnlyHiddenActionsBeside_Hides_AndShowsAgainWhenTheyDo()
    {
        // With no tab open, the Pause button is hidden.
        var layout = Build("action.connection.new", Sep, "action.recording.pause", Sep, "action.macros.manage");
        Describe(layout.Left).Should().Equal("action.connection.new", "sep", "action.recording.pause", "(sep)", "action.macros.manage");

        var tab = OpenTab();
        _host.StartRecording(tab);

        Describe(layout.Left).Should().Equal("action.connection.new", "sep", "action.recording.pause", "sep", "action.macros.manage");
    }

    [Fact]
    public void SeparatorBetweenGroupsThatAreBothHidden_Hides()
    {
        var layout = Build("action.recording.pause", Sep, "action.recording.resume", "action.recording.stop", Sep, "action.macros.manage");
        Describe(layout.Left).Should().Equal(
            "action.recording.pause", "(sep)", "action.recording.resume", "action.recording.stop", "(sep)", "action.macros.manage");

        var tab = OpenTab();
        _host.StartRecording(tab);

        // Recording: Pause and Stop show, Resume doesn't.
        Describe(layout.Left).Should().Equal(
            "action.recording.pause", "sep", "action.recording.resume", "action.recording.stop", "sep", "action.macros.manage");
    }

    [Fact]
    public void DefaultLayout_ShowsBothSeparators_WithNoTabOpen()
    {
        var layout = Build([.. ToolbarLayout.DefaultMain]);

        Describe(layout.Left).Count(s => s == "sep").Should().Be(2);
    }

    [Fact]
    public void ADisposedLayout_StopsFollowingTheActions()
    {
        var layout = Build("action.connection.new", Sep, "action.recording.pause");
        Describe(layout.Left).Should().Equal("action.connection.new", "(sep)", "action.recording.pause");
        layout.Dispose();

        var tab = OpenTab();
        _host.StartRecording(tab);

        Describe(layout.Left).Should().Equal("action.connection.new", "(sep)", "action.recording.pause");
    }
}
