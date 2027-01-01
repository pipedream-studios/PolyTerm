using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Macros;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers parameterised actions (issue #530): registry binding, saved layout format, editor, picker and command palette.</summary>
public sealed class ParameterisedActionTests : IDisposable
{
    private readonly ActionTestHost _host = new();
    private readonly MainViewModel _viewModel;
    private readonly List<MacroDefinition> _macros = [];
    private readonly List<ConnectionNodeViewModel> _connected = [];
    private readonly List<MacroDefinition> _ranMacros = [];
    private readonly List<SessionTabViewModel> _tabs = [];
    private readonly ActionRegistry _registry;

    public ParameterisedActionTests()
    {
        _viewModel = ActionTestHost.MakeViewModel();
        var handlers = _host.Handlers with
        {
            ConnectSaved = node => _connected.Add(node),
            GetMacros    = () => _macros,
            RunMacro     = macro => _ranMacros.Add(macro),
        };
        _registry = new ActionRegistry(_viewModel, handlers);
    }

    public void Dispose()
    {
        _registry.Detach();
        foreach (var tab in _tabs) tab.Dispose();
        _host.Dispose();
    }

    private ConnectionNodeViewModel AddSavedConnection(string name, string protocolId = "ssh", bool isAdHoc = false)
    {
        var profile = new ConnectionProfile { Id = Guid.NewGuid(), Name = name, ProtocolId = protocolId };
        var node = new ConnectionNodeViewModel(profile, _viewModel.ConnectionTree, isAdHoc);
        _viewModel.ConnectionTree.RootNodes = [.. _viewModel.ConnectionTree.RootNodes, node];
        return node;
    }

    private MacroDefinition AddMacro(string name, string body = "ls -la")
    {
        var macro = new MacroDefinition { Id = Guid.NewGuid(), Name = name, Body = body };
        _macros.Add(macro);
        return macro;
    }

    private SessionTabViewModel OpenTab()
    {
        var tab = ActionTestHost.MakeTab();
        _tabs.Add(tab);
        _viewModel.Tabs.Add(tab);
        _viewModel.ActiveTab = tab;
        return tab;
    }

    // ---- Registry & binding ----

    [Fact]
    public void ConnectSaved_BindsResolvesAndRunsTheMatchingConnection()
    {
        var prod = AddSavedConnection("Prod SSH", "ssh");
        AddSavedConnection("USB Port", "serial", isAdHoc: true);

        var spec = _registry["action.connection.connect"].ParameterSpec!;
        spec.GetChoices().Select(c => c.Label).Should().Equal("Prod SSH");

        var bound = _registry.Bind("action.connection.connect", prod.Profile.Id.ToString("D"), "Old Name")!;
        bound.Label.Should().Be("Prod SSH");
        bound.IconId.Should().Be("protocol.ssh");
        bound.IsEnabled.Should().BeTrue();
        bound.AutomationId.Should().Be($"ToolbarButton.action.connection.connect.{prod.Profile.Id:D}");

        bound.Command.Execute(null);
        _connected.Should().Equal(prod);
    }

    [Fact]
    public void MissingTarget_ShowsDisabledButtonWithFallbackLabelAndReason()
    {
        var missingId = Guid.NewGuid().ToString("D");
        var bound = _registry.Bind("action.connection.connect", missingId, "Deleted Box")!;

        bound.IsEnabled.Should().BeFalse();
        bound.ShowToolTipWhenDisabled.Should().BeTrue();
        bound.Label.Should().Be("Deleted Box");
        bound.ToolTip.Should().Contain("no longer exists");

        bound.Command.Execute(null);
        _connected.Should().BeEmpty();
    }

    [Fact]
    public void MissingTarget_WithoutCachedLabel_UsesDefaultMissingLabel()
    {
        var bound = _registry.Bind("action.macros.run", Guid.NewGuid().ToString("D"))!;

        bound.IsEnabled.Should().BeFalse();
        bound.Label.Should().Be("Missing macro");
        bound.ToolTip.Should().Contain("no longer exists");
    }

    [Fact]
    public void BoundConnection_UpdatesLiveWhenConnectionIsDeleted()
    {
        var box = AddSavedConnection("Staging");
        var bound = _registry.Bind("action.connection.connect", box.Profile.Id.ToString("D"), "Staging")!;
        bound.IsEnabled.Should().BeTrue();

        _viewModel.ConnectionTree.RootNodes = [];

        bound.IsEnabled.Should().BeFalse();
        bound.Label.Should().Be("Staging");
        bound.ToolTip.Should().Contain("no longer exists");
    }

    [Fact]
    public void BoundConnection_RenamedThenDeletedWithoutRestart_KeepsRenamedLabel()
    {
        var box = AddSavedConnection("Old Name");
        var bound = _registry.Bind("action.connection.connect", box.Profile.Id.ToString("D"), "Old Name")!;
        bound.Label.Should().Be("Old Name");

        // Rename in place and reload RootNodes.
        var renamedProfile = new ConnectionProfile { Id = box.Profile.Id, Name = "New Name", ProtocolId = "ssh" };
        _viewModel.ConnectionTree.RootNodes = [new ConnectionNodeViewModel(renamedProfile, _viewModel.ConnectionTree)];
        bound.Label.Should().Be("New Name");

        // Delete in the same session: disabled button should keep the renamed label, not revert to "Old Name".
        _viewModel.ConnectionTree.RootNodes = [];
        bound.IsEnabled.Should().BeFalse();
        bound.Label.Should().Be("New Name");
    }

    [Fact]
    public void ConnectSaved_IncludesFolderPathDetailForNestedConnections()
    {
        var prodFolder = new ConnectionNodeViewModel(
            new ConnectionProfile { Id = Guid.NewGuid(), Name = "Prod", IsFolder = true }, _viewModel.ConnectionTree);
        var euFolder = new ConnectionNodeViewModel(
            new ConnectionProfile { Id = Guid.NewGuid(), Name = "EU", IsFolder = true }, _viewModel.ConnectionTree);
        var box = new ConnectionNodeViewModel(
            new ConnectionProfile { Id = Guid.NewGuid(), Name = "ops_box", ProtocolId = "ssh" }, _viewModel.ConnectionTree);
        euFolder.Children.Add(box);
        prodFolder.Children.Add(euFolder);
        _viewModel.ConnectionTree.RootNodes = [prodFolder];

        var choice = _registry["action.connection.connect"].ParameterSpec!.GetChoices().Single();
        choice.Label.Should().Be("ops_box");
        choice.Detail.Should().Be("Prod / EU");
    }

    [Fact]
    public void RunMacro_RequiresActiveTerminalTab_AndRunsWhenOneIsOpen()
    {
        var macro = AddMacro("Deploy");
        var bound = _registry.Bind("action.macros.run", macro.Id.ToString("D"))!;

        bound.Label.Should().Be("Deploy");
        bound.IsEnabled.Should().BeFalse();
        bound.ToolTip.Should().Contain("terminal");
        bound.Command.Execute(null);
        _ranMacros.Should().BeEmpty();

        OpenTab();
        bound.IsEnabled.Should().BeTrue();
        bound.Command.Execute(null);
        _ranMacros.Should().Equal(macro);
    }

    [Fact]
    public void PaletteCommands_ExpandsSavedConnectionsAndMacros()
    {
        var box = AddSavedConnection("Web 01");
        var macro = AddMacro("Tail Logs");

        // With no active tab, connections appear and macros do not.
        var withoutTab = _registry.PaletteCommands().ToList();
        withoutTab.Should().Contain(c => c.Title == "Web 01" && c.Category == "Connect");
        withoutTab.Should().NotContain(c => c.Title == "Run Macro: Tail Logs");

        OpenTab();
        var withTab = _registry.PaletteCommands().ToList();
        var connectCmd = withTab.Single(c => c.Title == "Web 01" && c.Category == "Connect");
        var macroCmd = withTab.Single(c => c.Title == "Run Macro: Tail Logs" && c.Category == "Macros");

        connectCmd.Execute();
        macroCmd.Execute();
        _connected.Should().Equal(box);
        _ranMacros.Should().Equal(macro);
    }

    // ---- Saved layout format ----

    [Fact]
    public void Store_RoundTripsMixedPlainAndParameterisedItems_AndPreservesUnknownKeys()
    {
        var json = """
            {
              "toolbars": {
                "main": [
                  "action.connection.new",
                  { "action": "action.connection.connect", "param": "abc-123", "label": "Prod", "futureFlag": true, "futureList": [1, 2] },
                  "spacer",
                  "action.app.exit"
                ]
              }
            }
            """;
        var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
        var store = new ToolbarLayoutStore(settings, () => { });

        var loaded = store.GetItems(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain);
        loaded.Should().HaveCount(4);
        loaded[0].Should().Be(new ToolbarItem("action.connection.new"));
        loaded[1].Id.Should().Be("action.connection.connect");
        loaded[1].Parameter.Should().Be("abc-123");
        loaded[1].Label.Should().Be("Prod");
        loaded[1].Extra.Should().ContainKey("futureFlag").WhoseValue.Should().Be("true");
        loaded[1].Extra.Should().ContainKey("futureList").WhoseValue.Should().Be("[1,2]");

        // Saving back preserves plain strings as strings and keeps unknown keys on the object item.
        store.SetItems(ToolbarLayoutStore.Main, loaded);
        var saved = JsonSerializer.Serialize(settings);
        saved.Should().Contain("\"action.connection.new\"");
        saved.Should().Contain("\"futureFlag\":true");
        saved.Should().Contain("\"futureList\":[1,2]");

        var reloaded = new ToolbarLayoutStore(JsonSerializer.Deserialize<AppSettings>(saved)!, () => { })
            .GetItems(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain);
        reloaded.Should().Equal(loaded);
    }

    [Theory]
    [InlineData("""{"toolbars":{"main":[{"param":"abc"}]}}""")]
    [InlineData("""{"toolbars":{"main":[{"action":42}]}}""")]
    [InlineData("""{"toolbars":{"main":[{"action":"action.connection.connect","param":99}]}}""")]
    public void Store_MalformedObjectItem_FallsBackToBuiltIn(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
        var store = new ToolbarLayoutStore(settings, () => { });

        store.IsCustomised(ToolbarLayoutStore.Main).Should().BeFalse();
        store.GetItems(ToolbarLayoutStore.Main, ["action.app.exit"]).Should().Equal(new ToolbarItem("action.app.exit"));
    }

    // ---- ToolbarLayout ----

    [Fact]
    public void Layout_AllowsMultipleChoicesOfSameParameterisedAction_DeduplicatesSamePair_AndShowsMissingAsUnavailable()
    {
        var a = AddSavedConnection("Alpha");
        var b = AddSavedConnection("Beta");
        var gone = Guid.NewGuid().ToString("D");

        ToolbarItem[] items =
        [
            new("action.connection.connect", a.Profile.Id.ToString("D"), "Alpha"),
            new("action.connection.connect", b.Profile.Id.ToString("D"), "Beta"),
            new("action.connection.connect", a.Profile.Id.ToString("D"), "Alpha"), // duplicate pair -> skipped
            new("action.connection.connect", gone, "Removed Server"),              // missing -> disabled button
            new("action.connection.connect"),                                      // unbound template -> skipped
        ];

        using var layout = ToolbarLayout.Build(_registry, items);
        var buttons = layout.Left.OfType<UiAction>().ToList();
        buttons.Select(x => (x.Label, x.IsEnabled)).Should().Equal(
            ("Alpha", true),
            ("Beta", true),
            ("Removed Server", false));
    }

    // ---- ToolbarEditor ----

    [Fact]
    public void Editor_KeepsParameterisedTemplateAvailable_AddsMultiple_AndPreservesMissing()
    {
        var a = AddSavedConnection("Alpha");
        var b = AddSavedConnection("Beta");
        var gone = Guid.NewGuid().ToString("D");

        ToolbarItem[] initial =
        [
            new("action.connection.new"),
            new("action.connection.connect", gone, "Gone Box", new Dictionary<string, string> { ["extra"] = "1" }),
        ];
        var editor = new ToolbarEditor(_registry, initial, ToolbarOptions.Default, [new ToolbarItem("action.connection.new")]);

        editor.Current[1].IsUnavailable.Should().BeTrue();
        editor.Current[1].Title.Should().Be("Gone Box");
        editor.Available.Should().Contain(e => e.Id == "action.connection.connect" && e.IsParameterisedTemplate);

        var choices = editor.GetAvailableChoices("action.connection.connect");
        choices.Select(c => c.Label).Should().Equal("Alpha", "Beta");

        editor.AddParameterisedAt("action.connection.connect", choices[0], 1).Should().Be(1);
        editor.AddParameterisedAt("action.connection.connect", choices[0], 1).Should().Be(-1); // duplicate refused
        editor.Available.Should().Contain(e => e.Id == "action.connection.connect" && e.IsParameterisedTemplate);
        editor.GetAvailableChoices("action.connection.connect").Select(c => c.Label).Should().Equal("Beta");

        // Removing a bound item does not duplicate the template in Available.
        editor.Remove(1);
        editor.Available.Count(e => e.Id == "action.connection.connect").Should().Be(1);

        // Missing item's parameter, label and unknown extra key survive ToToolbarItems.
        var saved = editor.ToToolbarItems();
        saved[1].Parameter.Should().Be(gone);
        saved[1].Label.Should().Be("Gone Box");
        saved[1].Extra.Should().ContainKey("extra").WhoseValue.Should().Be("1");
    }

    // ---- Headless Avalonia UI tests ----

    [AvaloniaFact]
    public void PickerWindow_FiltersAndConfirmsSelectionWithKeys()
    {
        ActionParameterChoice[] choices =
        [
            new("1", "Alpha SSH", "Connect to Alpha SSH", Detail: "Prod / US"),
            new("2", "Beta RDP", "Connect to Beta RDP", Detail: "Prod / EU"),
        ];
        var picker = new ToolbarParameterPickerWindow("Choose a connection", "None.", choices);
        picker.Styles.Add(new FluentTheme());
        var content = picker.Content;
        picker.Content = null;
        picker.Content = content;
        picker.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            picker.VisibleChoices.Should().HaveCount(2);

            // Filtering with rendered ListBox rows exercises row recycling (regression for BuildRow null item crash).
            picker.SetFilter("b");
            Dispatcher.UIThread.RunJobs();
            picker.VisibleChoices.Select(c => c.Label).Should().Equal("Beta RDP");

            // Filter also matches folder detail.
            picker.SetFilter("us");
            Dispatcher.UIThread.RunJobs();
            picker.VisibleChoices.Select(c => c.Label).Should().Equal("Alpha SSH");

            picker.SetFilter("beta");
            Dispatcher.UIThread.RunJobs();
            picker.ConfirmSelected();
            picker.SelectedChoice.Should().Be(choices[1]);
        }
        finally
        {
            picker.Close();
        }
    }

    [AvaloniaFact]
    public void OverflowMenu_DoublesUnderscoresInBoundActionLabel()
    {
        var box = AddSavedConnection("ops_box");
        var bound = _registry.Bind("action.connection.connect", box.Profile.Id.ToString("D"), "ops_box")!;

        var flyout = MainToolbar.BuildMenu([bound]);
        var item = flyout.Items.OfType<MenuItem>().Single();
        item.Header.Should().Be("ops__box");
    }

    [AvaloniaFact]
    public void PaletteWindow_EnterOnParameterisedTemplate_OpensPickerAndAddsAfterChosen()
    {
        Dispatcher.UIThread.RunJobs();
        var box = AddSavedConnection("Prod");
        var editor = new ToolbarEditor(_registry, [new ToolbarItem("action.connection.new")], ToolbarOptions.Default,
            [new ToolbarItem("action.connection.new")]);
        editor.Chosen = 0;

        var main = new Window { Width = 900, Height = 200 };
        main.Styles.Add(new FluentTheme());
        main.Content = new ToolbarEditStrip(editor);
        main.Show();

        var palette = new ToolbarPaletteWindow(editor)
        {
            PickParameterOverride = id =>
            {
                id.Should().Be("action.connection.connect");
                return Task.FromResult<ActionParameterChoice?>(editor.GetAvailableChoices(id).Single());
            },
        };
        palette.Styles.Add(new FluentTheme());
        var content = palette.Content;
        palette.Content = null;
        palette.Content = content;
        palette.Show(main);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var visual = palette.GetVisualDescendants().OfType<ToolbarTile>().Single(t => t.Entry.Id == "action.connection.connect");
            visual.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Source = visual,
                Key = Key.Enter,
            });
            Dispatcher.UIThread.RunJobs();

            editor.Current.Select(e => e.Title).Should().Equal("New", "Prod");
            editor.Current[1].Parameter.Should().Be(box.Profile.Id.ToString("D"));
            palette.Status.Should().Contain("Added Prod");
            // Focus returns to the template tile so the next Enter does not activate Done (regression).
            visual.IsFocused.Should().BeTrue();
            palette.Accepted.Should().BeFalse();
        }
        finally
        {
            palette.Close();
            main.Close();
        }
    }

    [AvaloniaFact]
    public void PaletteWindow_CancelPicker_RestoresKeyboardFocusToTemplateTile()
    {
        Dispatcher.UIThread.RunJobs();
        AddSavedConnection("Prod");
        var editor = new ToolbarEditor(_registry, [new ToolbarItem("action.connection.new")], ToolbarOptions.Default,
            [new ToolbarItem("action.connection.new")]);

        var main = new Window { Width = 900, Height = 200 };
        main.Styles.Add(new FluentTheme());
        main.Content = new ToolbarEditStrip(editor);
        main.Show();

        ToolbarPaletteWindow? palette = null;
        palette = new ToolbarPaletteWindow(editor)
        {
            PickParameterOverride = _ =>
            {
                // Simulate Linux/macOS losing focus on the palette tile when the modal picker opens and closes.
                palette!.FocusManager?.Focus(null);
                return Task.FromResult<ActionParameterChoice?>(null);
            },
        };
        palette.Styles.Add(new FluentTheme());
        var content = palette.Content;
        palette.Content = null;
        palette.Content = content;
        palette.Show(main);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var visual = palette.GetVisualDescendants().OfType<ToolbarTile>().Single(t => t.Entry.Id == "action.connection.connect");
            visual.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Source = visual,
                Key = Key.Enter,
            });
            Dispatcher.UIThread.RunJobs();

            visual.IsFocused.Should().BeTrue();
            palette.Accepted.Should().BeFalse();
        }
        finally
        {
            palette.Close();
            main.Close();
        }
    }

    [AvaloniaFact]
    public void FocusActiveSurface_MovesFocusOffToolbarButton_ForFramebufferAndWhenNoSurfaceCanFocus()
    {
        var button = new Button { Content = "Macro" };
        var fb = new FramebufferSurface { Focusable = true };
        var win = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { button, fb } } };
        win.Styles.Add(new FluentTheme());
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            button.Focus();
            button.IsFocused.Should().BeTrue();

            WindowFocus.FocusActiveSurface(win);
            fb.IsFocused.Should().BeTrue();
            button.IsFocused.Should().BeFalse();

            // When no focusable surface is visible (e.g. non-focusable web surface), focus is cleared from the button.
            fb.IsVisible = false;
            button.Focus();
            button.IsFocused.Should().BeTrue();

            WindowFocus.FocusActiveSurface(win);
            button.IsFocused.Should().BeFalse();
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void EditStrip_DropParameterisedTemplate_OpensPickerAndInsertsAtGap()
    {
        Dispatcher.UIThread.RunJobs();
        var box = AddSavedConnection("Prod");
        var editor = new ToolbarEditor(_registry, [new ToolbarItem("action.connection.new")], ToolbarOptions.Default,
            [new ToolbarItem("action.connection.new")]);

        var strip = new ToolbarEditStrip(editor);
        var main = new Window { Width = 900, Height = 200 };
        main.Styles.Add(new FluentTheme());
        main.Content = strip;
        main.Show();

        var palette = new ToolbarPaletteWindow(editor)
        {
            PickParameterOverride = id => Task.FromResult<ActionParameterChoice?>(editor.GetAvailableChoices(id).Single()),
        };
        palette.Styles.Add(new FluentTheme());
        var content = palette.Content;
        palette.Content = null;
        palette.Content = content;
        palette.Show(main);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var template = editor.Available.Single(e => e.Id == "action.connection.connect");
            strip.Drop(new ToolbarDrag.Source(template, -1), 0);
            Dispatcher.UIThread.RunJobs();

            editor.Current.Select(e => e.Title).Should().Equal("Prod", "New");
            editor.Current[0].Parameter.Should().Be(box.Profile.Id.ToString("D"));
        }
        finally
        {
            palette.Close();
            main.Close();
        }
    }
}
