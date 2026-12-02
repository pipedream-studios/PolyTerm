using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="MainToolbar"/> (issue #449): the buttons it builds from the registry and how they follow the actions' state.</summary>
public sealed class MainToolbarTests : IDisposable
{
    public void Dispose() => IconLibrary.Use(null);

    private sealed record Rig(Window Window, ActionTestHost Host, MainViewModel ViewModel, ActionRegistry Registry)
    {
        public IReadOnlyList<Button> Buttons => Window.GetVisualDescendants().OfType<Button>().ToList();

        public Button Button(string automationId) =>
            Buttons.Single(b => AutomationProperties.GetAutomationId(b) == automationId);

        public IEnumerable<string> VisibleLabels => Buttons.Where(b => b.IsEffectivelyVisible).Select(Label);
    }

    private static string Label(Button button) => ((StackPanel)button.Content!).Children.OfType<TextBlock>().Single().Text!;

    private static IconPresenter Icon(Button button) =>
        ((StackPanel)button.Content!).Children.OfType<IconPresenter>().Single();

    private static Rig Show(params string[] items) => ShowLooking(null, items);

    private static Rig ShowLooking(ToolbarOptions? options, params string[] items)
    {
        var host = new ActionTestHost();
        var viewModel = ActionTestHost.MakeViewModel();
        var registry = new ActionRegistry(viewModel, host.Handlers);
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(registry, items.Length > 0 ? items : ToolbarLayout.DefaultMain), options);
        var window = new Window { Width = 1200, Height = 200 };
        // The test app has no control theme, and without one an ItemsControl builds nothing.
        window.Styles.Add(new FluentTheme());
        window.Content = toolbar;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return new Rig(window, host, viewModel, registry);
    }

    [AvaloniaFact]
    public void DefaultToolbar_WithNoTab_ShowsTheSameButtonsAsBefore()
    {
        var rig = Show();

        rig.VisibleLabels.Should().Equal("New", "Quick", "Shell", "SFTP", "Record", "Broadcast", "Macros", "Exit");
        rig.Buttons.Where(b => b.IsEffectivelyVisible && !b.IsEffectivelyEnabled).Select(Label)
            .Should().Equal("SFTP", "Record");
    }

    [AvaloniaFact]
    public void ALayoutFromSettings_IsDrawnAsGiven_WithStrayLinesAndUnknownIdsLeftOut()
    {
        var rig = Show("separator", "action.macros.manage", "action.fromNewerBuild.thing", "separator", "separator",
            "action.connection.new", "spacer", "action.app.exit", "separator");

        rig.VisibleLabels.Should().Equal("Macros", "New", "Exit");
        rig.Window.GetVisualDescendants().OfType<Border>().Where(b => b.Width == 1 && b.IsEffectivelyVisible)
            .Should().HaveCount(1);
    }

    [AvaloniaFact]
    public void Buttons_HaveTheirAutomationIds()
    {
        var rig = Show();

        rig.Button("NewConnectionButton").Should().NotBeNull();
        rig.Button("QuickConnectButton").Should().NotBeNull();
        rig.Button("NewLocalShellButton").Should().NotBeNull();
        rig.Button("ToolbarButton.action.broadcast.toggle").Should().NotBeNull();
    }

    [AvaloniaFact]
    public void ClickingAButton_RunsItsAction()
    {
        var rig = Show();
        var button = rig.Button("NewConnectionButton");

        button.Command!.Execute(button.CommandParameter);

        rig.Host.Ran.Should().Equal("NewConnection");
    }

    [AvaloniaFact]
    public void OnlyTheSftpButton_ShowsItsToolTipWhileDisabled()
    {
        var rig = Show();

        rig.Buttons.Where(ToolTip.GetShowOnDisabled).Select(Label).Should().Equal("SFTP");
        ToolTip.GetTip(rig.Button("ToolbarButton.action.sftp.toggle")).Should().Be("Toggle SFTP Panel");
    }

    [AvaloniaFact]
    public void BroadcastButton_IsMarkedCheckedWhileBroadcasting()
    {
        var rig = Show();
        var button = rig.Button("ToolbarButton.action.broadcast.toggle");
        button.Classes.Should().NotContain("checked");

        rig.ViewModel.BroadcastEnabled = true;
        Dispatcher.UIThread.RunJobs();

        button.Classes.Should().Contain("checked");
    }

    [AvaloniaFact]
    public void RecordingToggleButton_FollowsTheRecording_IconColourIncluded()
    {
        var rig = Show("action.recording.toggle");
        using var host = rig.Host;
        var button = rig.Button("ToolbarButton.action.recording.toggle");
        var icon = Icon(button);
        Color? IconColor() => (icon.Foreground as ISolidColorBrush)?.Color;
        var recordingRed = Token(rig.Window, "PolyTerm.Recording.Active");

        Label(button).Should().Be("Record");
        icon.IconId.Should().Be("action.recording.start");
        IconColor().Should().Be(recordingRed);

        using var tab = ActionTestHost.MakeTab();
        rig.ViewModel.Tabs.Add(tab);
        rig.ViewModel.ActiveTab = tab;
        host.StartRecording(tab);
        Dispatcher.UIThread.RunJobs();

        Label(button).Should().Be("Pause");
        icon.IconId.Should().Be("action.recording.pause");
        ToolTip.GetTip(button).Should().Be("Pause Recording");
        IconColor().Should().NotBe(recordingRed, "Pause uses the normal text colour");

        tab.PauseRecording();
        Dispatcher.UIThread.RunJobs();

        Label(button).Should().Be("Resume");
        IconColor().Should().Be(recordingRed);
        tab.StopRecording();
    }

    [AvaloniaFact]
    public void ByDefault_ButtonsShowTheirEmoji_AtTheSameSizeAsBefore()
    {
        var rig = Show();

        foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
        {
            var glyph = Icon(button).Child.Should().BeOfType<TextBlock>().Subject;
            glyph.Text.Should().Be(rig.Registry[Icon(button).IconId!].Glyph);
            glyph.FontSize.Should().Be(20);
        }
    }

    [AvaloniaFact]
    public void WithLabelsHidden_TheTextIsGone_ButEachButtonKeepsItsAccessibleName()
    {
        var rig = ShowLooking(new ToolbarOptions(ShowLabels: false));

        foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
        {
            ((StackPanel)button.Content!).Children.OfType<TextBlock>().Single().IsEffectivelyVisible.Should().BeFalse();
            button.MinWidth.Should().Be(0);
        }
        AutomationProperties.GetName(rig.Button("NewConnectionButton")).Should().Be("New");
        rig.Button("NewConnectionButton").Bounds.Width.Should().BeLessThan(64, "no text to make it wide");
    }

    [AvaloniaFact]
    public void SmallIcons_TakeLessRoomRoundThem_AndWithoutLabelsLessStill()
    {
        double Width(ToolbarOptions options) => ShowLooking(options).Button("NewConnectionButton").Bounds.Width;
        var normal = Width(new ToolbarOptions());
        var small = Width(new ToolbarOptions(IconSize: ToolbarIconSize.Small));
        var smallNoLabels = Width(new ToolbarOptions(ShowLabels: false, IconSize: ToolbarIconSize.Small));

        small.Should().BeLessThan(normal, "a smaller icon should save room on the bar");
        smallNoLabels.Should().BeLessThan(small);
        ShowLooking(new ToolbarOptions(IconSize: ToolbarIconSize.Small)).Button("NewConnectionButton").MinWidth.Should().Be(48);
    }

    [AvaloniaTheory]
    [InlineData(ToolbarIconSize.Small, 16, 15)]
    [InlineData(ToolbarIconSize.Normal, 22, 20)]
    [InlineData(ToolbarIconSize.Large, 30, 27)]
    public void TheIconSize_SetsEveryIcon(ToolbarIconSize size, double icon, double glyphFont)
    {
        var rig = ShowLooking(new ToolbarOptions(IconSize: size));

        foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
        {
            Icon(button).Size.Should().Be(icon);
            ((TextBlock)Icon(button).Child!).FontSize.Should().BeApproximately(glyphFont, 1);
        }
    }

    [AvaloniaFact]
    public void ShowingAnotherLook_ChangesTheSameToolbar()
    {
        var rig = ShowLooking(new ToolbarOptions(false, ToolbarIconSize.Large));
        var toolbar = (MainToolbar)rig.Window.Content!;

        toolbar.Show(ToolbarLayout.Build(rig.Registry, ToolbarLayout.DefaultMain));
        Dispatcher.UIThread.RunJobs();

        Label(rig.Button("NewConnectionButton")).Should().Be("New");
        rig.Button("NewConnectionButton").GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "New")
            .IsEffectivelyVisible.Should().BeTrue();
        Icon(rig.Button("NewConnectionButton")).Size.Should().Be(22);
    }

    [AvaloniaFact]
    public void WithTheLucideSet_EveryButtonDrawsAnIcon()
    {
        var rig = Show();

        IconLibrary.Use(IconLibrary.BuiltIn["lucide"]);
        Dispatcher.UIThread.RunJobs();

        foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
        {
            Icon(button).Child.Should().BeOfType<Viewbox>($"{Label(button)} has a Lucide icon");
            Icon(button).Size.Should().Be(22);
        }
    }

    [AvaloniaTheory]
    [InlineData("classic")]
    [InlineData("lucide")]
    public void ADisabledButton_HasNoBox_AndAFadedIcon(string setId)
    {
        IconLibrary.Use(IconLibrary.BuiltIn[setId]);
        var rig = Show();
        var record = rig.Button("ToolbarButton.action.recording.start");
        var enabled = rig.Button("NewConnectionButton");

        record.IsEffectivelyEnabled.Should().BeFalse("there is no tab to record");
        Box(record).Should().Be((Colors.Transparent, Colors.Transparent));
        Icon(record).Opacity.Should().Be(0.35);
        Icon(enabled).Opacity.Should().Be(1);
    }

    [AvaloniaFact]
    public void AButtonThatIsOn_IsFilledAndOutlined_WithThePointerOverItToo()
    {
        var rig = Show();
        var button = rig.Button("ToolbarButton.action.broadcast.toggle");
        var on = (Token(rig.Window, "PolyTerm.Toolbar.Checked.Background"), Token(rig.Window, "PolyTerm.Toolbar.Checked.Border"));
        Box(button).Should().Be((Colors.Transparent, Colors.Transparent));
        var size = button.Bounds.Size;

        rig.ViewModel.BroadcastEnabled = true;
        Dispatcher.UIThread.RunJobs();

        Box(button).Should().Be(on);
        button.Bounds.Size.Should().Be(size, "turning a button on mustn't move the others");

        ((IPseudoClasses)button.Classes).Set(":pointerover", true);
        Dispatcher.UIThread.RunJobs();

        Box(button).Should().Be(on);
    }

    [AvaloniaFact]
    public void ADrawnIcon_TakesTheForeground_AndFadesLikeAnyOtherWhenDisabled()
    {
        IconLibrary.Use(IconLibrary.BuiltIn["lucide"]);
        var rig = Show();
        var button = rig.Button("NewConnectionButton");
        Color? Stroke() => (Icon(button).GetVisualDescendants().OfType<Shape>().First().Stroke as ISolidColorBrush)?.Color;
        var enabled = Stroke();

        enabled.Should().NotBeNull();
        button.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();

        Stroke().Should().Be(enabled, "only the fading marks it, not a second grey on top");
        Icon(button).Opacity.Should().Be(0.35);
    }

    /// <summary>The fill and outline drawn behind a button, which is the presenter inside it.</summary>
    private static (Color Fill, Color Outline) Box(Button button)
    {
        var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
        return (((ISolidColorBrush)presenter.Background!).Color, ((ISolidColorBrush)presenter.BorderBrush!).Color);
    }

    private static Color Token(Window window, string key)
    {
        window.TryFindResource(key, window.ActualThemeVariant, out var brush).Should().BeTrue(key);
        return ((ISolidColorBrush)brush!).Color;
    }
}
