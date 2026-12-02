using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="CustomiseToolbarWindow"/> (issue #454): the dialog's buttons and keys drive the editor, and OK and Cancel close it.</summary>
public sealed class CustomiseToolbarWindowTests : IDisposable
{
    private static readonly string[] Items = ["action.connection.new", "action.macros.manage", "action.app.exit"];

    private readonly ActionTestHost _host = new();
    private readonly ToolbarEditor _editor;

    public CustomiseToolbarWindowTests()
    {
        var registry = new ActionRegistry(ActionTestHost.MakeViewModel(), _host.Handlers);
        _editor = new ToolbarEditor(registry, Items, ToolbarOptions.Default, ToolbarLayout.DefaultMain);
    }

    public void Dispose() => _host.Dispose();

    private CustomiseToolbarWindow Open()
    {
        var window = new CustomiseToolbarWindow(_editor);
        window.Styles.Add(new FluentTheme());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static T Named<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static void Click(Button button)
    {
        button.IsEnabled.Should().BeTrue($"{button.Content} should be usable");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Sends a key to a list as if it had the focus. The headless window has none to give.</summary>
    private static void PressKey(Control target, Key key, KeyModifiers modifiers)
    {
        target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void ItShowsBothLists_AndTheLook()
    {
        var window = Open();

        Named<ListBox>(window, "CurrentList").ItemCount.Should().Be(3);
        Named<ListBox>(window, "AvailableList").ItemCount.Should().Be(_editor.Available.Count);
        Named<CheckBox>(window, "LabelsBox").IsChecked.Should().BeTrue();
        Named<ComboBox>(window, "SizeBox").SelectedIndex.Should().Be((int)ToolbarIconSize.Normal);
    }

    [AvaloniaFact]
    public void Add_PutsTheSelectedActionAfterTheSelectedItem_AndSelectsIt()
    {
        var window = Open();
        var available = Named<ListBox>(window, "AvailableList");
        var current = Named<ListBox>(window, "CurrentList");
        var wanted = _editor.Available.Single(e => e.Id == "action.broadcast.toggle");
        available.SelectedItem = wanted;
        current.SelectedIndex = 0;

        Click(Named<Button>(window, "AddButton"));

        _editor.ToItems().Should().Equal("action.connection.new", "action.broadcast.toggle", "action.macros.manage", "action.app.exit");
        current.SelectedIndex.Should().Be(1);
        available.SelectedItem.Should().NotBe(wanted).And.NotBeNull("the next action is ready to add");
    }

    [AvaloniaFact]
    public void Remove_TakesTheSelectedItemOff_AndSelectsTheNext()
    {
        var window = Open();
        var current = Named<ListBox>(window, "CurrentList");
        current.SelectedIndex = 1;

        Click(Named<Button>(window, "RemoveButton"));

        _editor.ToItems().Should().Equal("action.connection.new", "action.app.exit");
        current.SelectedIndex.Should().Be(1);
        _editor.Available.Should().Contain(e => e.Id == "action.macros.manage");
    }

    [AvaloniaFact]
    public void TheButtons_AreOnlyUsableWhereTheyApply()
    {
        var window = Open();
        var current = Named<ListBox>(window, "CurrentList");

        current.SelectedIndex = -1;
        Named<Button>(window, "RemoveButton").IsEnabled.Should().BeFalse();
        Named<Button>(window, "UpButton").IsEnabled.Should().BeFalse();
        Named<Button>(window, "DownButton").IsEnabled.Should().BeFalse();

        current.SelectedIndex = 0;
        Named<Button>(window, "UpButton").IsEnabled.Should().BeFalse("it is first");
        Named<Button>(window, "DownButton").IsEnabled.Should().BeTrue();

        current.SelectedIndex = 2;
        Named<Button>(window, "DownButton").IsEnabled.Should().BeFalse("it is last");
    }

    [AvaloniaFact]
    public void MoveButtons_ReorderTheSelectedItem_AndKeepItSelected()
    {
        var window = Open();
        var current = Named<ListBox>(window, "CurrentList");
        current.SelectedIndex = 1;

        Click(Named<Button>(window, "UpButton"));

        _editor.ToItems().Should().Equal("action.macros.manage", "action.connection.new", "action.app.exit");
        current.SelectedIndex.Should().Be(0);

        Click(Named<Button>(window, "DownButton"));
        Click(Named<Button>(window, "DownButton"));

        _editor.ToItems().Should().Equal("action.connection.new", "action.app.exit", "action.macros.manage");
        current.SelectedIndex.Should().Be(2);
    }

    [AvaloniaFact]
    public void TheSpacerButton_IsOffOnceThereIsASpacer()
    {
        var window = Open();
        var spacer = Named<Button>(window, "SpacerButton");
        spacer.IsEnabled.Should().BeTrue();

        Click(spacer);

        _editor.ToItems().Should().Contain(ToolbarLayout.Spacer);
        spacer.IsEnabled.Should().BeFalse();
    }

    [AvaloniaFact]
    public void TheListsTakeKeys_ForAddingRemovingAndMoving()
    {
        var window = Open();
        var available = Named<ListBox>(window, "AvailableList");
        var current = Named<ListBox>(window, "CurrentList");

        available.SelectedIndex = 0;
        var added = ((ToolbarEntry)available.SelectedItem!).Id;
        PressKey(available, Key.Right, KeyModifiers.Alt);
        _editor.ToItems().Should().Contain(added);

        current.SelectedIndex = 0;
        PressKey(current, Key.Down, KeyModifiers.Alt);
        _editor.ToItems()[1].Should().Be("action.connection.new");
        PressKey(current, Key.Up, KeyModifiers.Alt);
        _editor.ToItems()[0].Should().Be("action.connection.new");

        current.SelectedIndex = 0;
        PressKey(current, Key.Delete, KeyModifiers.None);
        _editor.ToItems().Should().NotContain("action.connection.new");
        _editor.Available.Should().Contain(e => e.Id == "action.connection.new");
    }

    [AvaloniaFact]
    public void TheLookControls_SetTheEditor()
    {
        var window = Open();

        Named<CheckBox>(window, "LabelsBox").IsChecked = false;
        Named<ComboBox>(window, "SizeBox").SelectedIndex = (int)ToolbarIconSize.Large;

        _editor.Options.Should().Be(new ToolbarOptions(false, ToolbarIconSize.Large));
    }

    [AvaloniaFact]
    public void ResetToDefault_ShowsTheBuiltInToolbar_WithoutClosing()
    {
        var window = Open();
        Named<CheckBox>(window, "LabelsBox").IsChecked = false;
        Named<ComboBox>(window, "SizeBox").SelectedIndex = (int)ToolbarIconSize.Small;
        var reset = window.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Reset to _default");

        Click(reset);

        _editor.IsDefault.Should().BeTrue();
        Named<CheckBox>(window, "LabelsBox").IsChecked.Should().BeTrue();
        Named<ComboBox>(window, "SizeBox").SelectedIndex.Should().Be((int)ToolbarIconSize.Normal);
        window.IsVisible.Should().BeTrue();
        Named<ListBox>(window, "CurrentList").ItemCount.Should().Be(ToolbarLayout.DefaultMain.Count);
    }

    [AvaloniaTheory]
    [InlineData("OK", true)]
    [InlineData("Cancel", false)]
    public async Task OkAndCancel_CloseWithTheAnswer(string button, bool expected)
    {
        var owner = new Window();
        owner.Show();
        var window = new CustomiseToolbarWindow(_editor);
        window.Styles.Add(new FluentTheme());
        var answer = window.ShowDialog<bool>(owner);
        Dispatcher.UIThread.RunJobs();

        Click(window.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == button));

        (await answer).Should().Be(expected);
    }
}

