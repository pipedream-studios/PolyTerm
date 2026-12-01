using Avalonia.Automation;
using Avalonia.Controls;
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
public sealed class MainToolbarTests
{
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

    private static Rig Show(params string[] items)
    {
        var host = new ActionTestHost();
        var viewModel = ActionTestHost.MakeViewModel();
        var registry = new ActionRegistry(viewModel, host.Handlers);
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(registry, items.Length > 0 ? items : ToolbarLayout.DefaultMain));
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
            .Should().Equal("Record");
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
        var unchecked_ = ((ISolidColorBrush)button.Background!).Color;

        rig.ViewModel.BroadcastEnabled = true;
        Dispatcher.UIThread.RunJobs();

        button.Classes.Should().Contain("checked");
        ((ISolidColorBrush)button.Background!).Color.Should().NotBe(unchecked_);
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
    public void EveryButton_DrawsAnIconFromTheDefaultSet()
    {
        var rig = Show();

        foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
        {
            Icon(button).Child.Should().BeOfType<Viewbox>($"{Label(button)} has a Lucide icon");
            Icon(button).Size.Should().Be(22);
        }
    }

    [AvaloniaFact]
    public void WithTheClassicSet_ButtonsShowTheirEmoji_AtTheSameSizeAsBefore()
    {
        var rig = Show();
        try
        {
            IconLibrary.Use(IconLibrary.BuiltIn["classic"]);
            Dispatcher.UIThread.RunJobs();

            foreach (var button in rig.Buttons.Where(b => b.IsEffectivelyVisible))
            {
                var glyph = Icon(button).Child.Should().BeOfType<TextBlock>().Subject;
                glyph.Text.Should().Be(rig.Registry[Icon(button).IconId!].Glyph);
                glyph.FontSize.Should().Be(20);
            }
        }
        finally
        {
            IconLibrary.Use(null);
        }
    }

    [AvaloniaFact]
    public void IconColour_FollowsTheButtonsForeground_IncludingWhenDisabled()
    {
        var rig = Show();
        var button = rig.Button("NewConnectionButton");
        Color? Stroke() => (Icon(button).GetVisualDescendants().OfType<Shape>().First().Stroke as ISolidColorBrush)?.Color;
        var enabled = Stroke();

        enabled.Should().NotBeNull();
        button.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();

        Stroke().Should().NotBe(enabled, "a disabled button's icon greys with its label");
    }

    private static Color Token(Window window, string key)
    {
        window.TryFindResource(key, window.ActualThemeVariant, out var brush).Should().BeTrue(key);
        return ((ISolidColorBrush)brush!).Color;
    }
}
