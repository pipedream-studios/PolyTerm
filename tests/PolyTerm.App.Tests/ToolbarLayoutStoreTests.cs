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
        var settings = FromJson("""{"toolbars":{"sftp":["sftp.up","sftp.refresh"],"main":["action.app.exit"]}}""");
        var store = new ToolbarLayoutStore(settings, () => { });

        store.Set(Main, ["action.connection.new"]);

        var written = JsonSerializer.Serialize(settings);
        written.Should().Contain("""{"sftp":["sftp.up","sftp.refresh"],"main":["action.connection.new"]}""");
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

    [Fact]
    public void WithNoLayouts_NothingIsWrittenToTheFile()
    {
        JsonSerializer.Serialize(new AppSettings()).Should().NotContain("toolbars");
    }
}
