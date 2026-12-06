using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="ToolbarLayoutStore"/> (issue #453): saved toolbar layouts in settings. No file is touched.</summary>
public sealed class ToolbarLayoutStoreTests
{
    private const string Main = ToolbarLayoutStore.Main;
    private static readonly string[] Built = ["action.connection.new", "action.app.exit"];

    private readonly AppSettings _settings = new();
    private readonly ToolbarLayoutStore _store;
    private readonly List<string> _changed = [];
    private int _saves;

    public ToolbarLayoutStoreTests()
    {
        _store = new ToolbarLayoutStore(_settings, () => _saves++);
        _store.Changed += (_, toolbar) => _changed.Add(toolbar);
    }

    private static AppSettings FromJson(string json) => JsonSerializer.Deserialize<AppSettings>(json)!;

    [Fact]
    public void WithNoEntry_TheBuiltInLayoutApplies()
    {
        _store.IsCustomised(Main).Should().BeFalse();
        _store.Get(Main, Built).Should().Equal(Built);
    }

    [Fact]
    public void ASavedLayout_ComesBack_UnknownIdsIncluded()
    {
        _store.Set(Main, ["action.macros.manage", "action.fromNewerBuild.thing", "separator", "spacer"]);

        _store.IsCustomised(Main).Should().BeTrue();
        _store.Get(Main, Built).Should().Equal("action.macros.manage", "action.fromNewerBuild.thing", "separator", "spacer");
    }

    [Fact]
    public void AnEmptyLayout_IsASavedLayout_NotTheBuiltInOne()
    {
        _store.Set(Main, []);

        _store.IsCustomised(Main).Should().BeTrue();
        _store.Get(Main, Built).Should().BeEmpty();
    }

    [Fact]
    public void Set_SavesOnceAndAnnouncesTheToolbar()
    {
        _store.Set(Main, ["action.macros.manage"]);

        _saves.Should().Be(1);
        _changed.Should().Equal(Main);
    }

    [Fact]
    public void Reset_GoesBackToTheBuiltInLayout_AndLeavesNothingInSettings()
    {
        _store.Set(Main, ["action.macros.manage"]);
        _changed.Clear();

        _store.Reset(Main);

        _store.IsCustomised(Main).Should().BeFalse();
        _store.Get(Main, Built).Should().Equal(Built);
        _settings.Toolbars.Should().BeNull();
        _saves.Should().Be(2);
        _changed.Should().Equal(Main);
    }

    [Fact]
    public void Reset_WithNothingSaved_DoesNothing()
    {
        _store.Reset(Main);

        _saves.Should().Be(0);
        _changed.Should().BeEmpty();
    }

    [Fact]
    public void SettingOneToolbar_KeepsAnotherOneThisBuildDoesNotKnow()
    {
        var settings = FromJson("""{"toolbars":{"later":["action.sftp.up","action.sftp.refresh"],"main":["action.app.exit"]}}""");
        var store = new ToolbarLayoutStore(settings, () => { });

        store.Set(Main, ["action.connection.new"]);

        var written = JsonSerializer.Serialize(settings);
        written.Should().Contain("""{"later":["action.sftp.up","action.sftp.refresh"],"main":["action.connection.new"]}""");
    }

    [Fact]
    public void ALayoutInTheSettingsFile_IsReadBack()
    {
        var store = new ToolbarLayoutStore(
            FromJson("""{"toolbars":{"main":["action.macros.manage","spacer","action.app.exit"]}}"""), () => { });

        store.Get(Main, Built).Should().Equal("action.macros.manage", "spacer", "action.app.exit");
    }

    [Theory]
    [InlineData("""{"toolbars":{"main":"action.app.exit"}}""")]
    [InlineData("""{"toolbars":{"main":null}}""")]
    [InlineData("""{"toolbars":{"main":{"0":"action.app.exit"}}}""")]
    [InlineData("""{"toolbars":{"main":["action.app.exit",7]}}""")]
    [InlineData("""{"toolbars":{}}""")]
    [InlineData("""{}""")]
    public void ALayoutThatIsNotAListOfNames_CountsAsNone(string json)
    {
        var store = new ToolbarLayoutStore(FromJson(json), () => { });

        store.IsCustomised(Main).Should().BeFalse();
        store.Get(Main, Built).Should().Equal(Built);
    }

    private string Written() => JsonSerializer.Serialize(_settings);

    [Fact]
    public void WithNoEntry_TheLookIsTheDefaultOne()
    {
        _store.GetOptions(Main).Should().Be(ToolbarOptions.Default);
    }

    [Fact]
    public void ALookAndItems_AreSavedTogether_AndReadBack()
    {
        _store.Set(Main, ["action.macros.manage", "spacer"], new ToolbarOptions(false, ToolbarIconSize.Large));

        _store.Get(Main, Built).Should().Equal("action.macros.manage", "spacer");
        _store.GetOptions(Main).Should().Be(new ToolbarOptions(false, ToolbarIconSize.Large));
        Written().Should().Contain("""{"main":{"items":["action.macros.manage","spacer"],"showLabels":false,"iconSize":"large"}}""");
    }

    [Theory]
    [InlineData(ToolbarSpacing.Compact, "compact")]
    [InlineData(ToolbarSpacing.Roomy, "roomy")]
    public void TheSpacing_IsSavedWithTheLook_AndReadBack(ToolbarSpacing spacing, string written)
    {
        _store.Set(Main, null, new ToolbarOptions(Spacing: spacing));

        _store.GetOptions(Main).Should().Be(new ToolbarOptions(Spacing: spacing));
        _store.IsCustomised(Main).Should().BeFalse("the spacing alone keeps the built-in items");
        Written().Should().Contain($$$"""{"main":{"spacing":"{{{written}}}"}}""");
    }

    [Fact]
    public void NormalSpacing_IsNotWritten()
    {
        _store.Set(Main, null, new ToolbarOptions(false, ToolbarIconSize.Large, ToolbarSpacing.Normal));

        Written().Should().Contain("""{"main":{"showLabels":false,"iconSize":"large"}}""");
    }

    [Theory]
    [InlineData("""{"toolbars":{"main":{"spacing":"tight"}}}""")]
    [InlineData("""{"toolbars":{"main":{"spacing":2}}}""")]
    [InlineData("""{"toolbars":{"main":{"spacing":null}}}""")]
    public void ASpacingThatIsNotReadable_IsNormal(string json)
    {
        new ToolbarLayoutStore(FromJson(json), () => { }).GetOptions(Main).Spacing.Should().Be(ToolbarSpacing.Normal);
    }

    [Fact]
    public void ItemsAlone_AreWrittenAsAPlainList_ThatEarlierBuildsRead()
    {
        _store.Set(Main, ["action.macros.manage"], new ToolbarOptions());

        Written().Should().Contain("""{"main":["action.macros.manage"]}""");
    }

    [Fact]
    public void ALookWithNoItems_KeepsTheBuiltInItems()
    {
        _store.Set(Main, null, new ToolbarOptions(ShowLabels: false));

        _store.IsCustomised(Main).Should().BeFalse("no list of items is saved");
        _store.Get(Main, Built).Should().Equal(Built);
        _store.GetOptions(Main).ShowLabels.Should().BeFalse();
        Written().Should().Contain("""{"main":{"showLabels":false}}""");
    }

    [Fact]
    public void SettingItems_LeavesTheLookAlone()
    {
        _store.Set(Main, ["action.macros.manage"], new ToolbarOptions(false, ToolbarIconSize.Small));

        _store.Set(Main, ["action.app.exit"]);

        _store.Get(Main, Built).Should().Equal("action.app.exit");
        _store.GetOptions(Main).Should().Be(new ToolbarOptions(false, ToolbarIconSize.Small));
    }

    [Fact]
    public void BuiltInItemsWithTheDefaultLook_AreNothingSaved()
    {
        _store.Set(Main, ["action.macros.manage"], new ToolbarOptions(false));
        _changed.Clear();

        _store.Set(Main, null, ToolbarOptions.Default);

        _store.IsCustomised(Main).Should().BeFalse();
        _settings.Toolbars.Should().BeNull();
        _changed.Should().Equal(Main);
    }

    [Fact]
    public void KeysThisBuildDoesNotKnow_SurviveASave()
    {
        var settings = FromJson("""{"toolbars":{"main":{"items":["action.app.exit"],"density":"tight","showLabels":false}}}""");
        var store = new ToolbarLayoutStore(settings, () => { });

        store.Set(Main, ["action.connection.new"]);

        JsonSerializer.Serialize(settings).Should().Contain(
            """{"main":{"density":"tight","items":["action.connection.new"],"showLabels":false}}""");
    }

    [Theory]
    [InlineData("""{"toolbars":{"main":{"showLabels":"no","iconSize":"huge"}}}""")]
    [InlineData("""{"toolbars":{"main":{"showLabels":null,"iconSize":3}}}""")]
    [InlineData("""{"toolbars":{"main":["action.app.exit"]}}""")]
    public void ALookThatIsNotReadable_CountsAsTheDefault(string json)
    {
        new ToolbarLayoutStore(FromJson(json), () => { }).GetOptions(Main).Should().Be(ToolbarOptions.Default);
    }

    [Fact]
    public void AnObjectWithItemsThatAreNotNames_HasNoItems_ButKeepsItsLook()
    {
        var store = new ToolbarLayoutStore(FromJson("""{"toolbars":{"main":{"items":[1],"iconSize":"small"}}}"""), () => { });

        store.IsCustomised(Main).Should().BeFalse();
        store.GetOptions(Main).IconSize.Should().Be(ToolbarIconSize.Small);
    }

    [Fact]
    public void Reset_DropsTheLookToo()
    {
        _store.Set(Main, null, new ToolbarOptions(false, ToolbarIconSize.Large));

        _store.Reset(Main);

        _store.GetOptions(Main).Should().Be(ToolbarOptions.Default);
        _settings.Toolbars.Should().BeNull();
    }

    [Fact]
    public void WithNoLayouts_NothingIsWrittenToTheFile()
    {
        JsonSerializer.Serialize(new AppSettings()).Should().NotContain("toolbars");
    }
}
