using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The main window's dialogs for connections (new, edit, rename, new folder, quick connect and the warning about an old
/// FreeRDP), each from the menu, the tree or wherever else the user starts it, and the new local shell.
/// </summary>
[Collection("AppSettings")]
public sealed class WindowConnectionsTests
{
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly List<ConnectionProfile> _saved = [];
    private int _freeRdpSaves;

    private MainWindowHost Host(AppSettings? warnings = null)
    {
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns(ConnectionEditor.RdpVncAndSsh);
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => _saved.Add(p))
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));
        return new MainWindowHost(services =>
        {
            services.AddSingleton(store.Object);
            services.AddSingleton(registry.Object);
            services.AddSingleton(_sessions.Object);
            services.AddSingleton<IBundledX11ServerProvider>(NullBundledX11ServerProvider.Instance);
            if (warnings is not null)
                services.AddSingleton(new LinuxFreeRdpVersionCheck(warnings, () => _freeRdpSaves++, isLinux: true, () => new Version(3, 15, 0),
                    NullLogger<LinuxFreeRdpVersionCheck>.Instance));
        });
    }

    private static T Dialog<T>(MainWindowHost host) where T : Window
    {
        host.Settle();
        var dialog = host.Window.OwnedWindows.Should().ContainSingle().Subject.Should().BeOfType<T>().Subject;
        dialog.IsDialog.Should().BeTrue();
        return dialog;
    }

    private static void Press(MainWindowHost host, Window dialog, string button)
    {
        var control = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == button);
        if (control.Command is { } command) command.Execute(control.CommandParameter);
        else control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Settle();
    }

    /// <summary>The menu of the tree itself, not of a row in it.</summary>
    private static void ChooseFromTheTreesMenu(MainWindowHost host, string header) =>
        host.Window.GetVisualDescendants().OfType<TreeView>().First().ContextMenu!.Items.OfType<MenuItem>()
            .Single(i => i.Header as string == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static string? Protocol(NewConnectionWindow dialog) => ((NewConnectionViewModel)dialog.DataContext!).SelectedProtocol?.Id;

    // ----- New, edit and rename -----

    [AvaloniaFact]
    public void NewConnection_OpensOverTheMainWindow_ForSsh()
    {
        using var host = Host();
        host.PressNewConnection();
        var dialog = Dialog<NewConnectionWindow>(host);
        Protocol(dialog).Should().Be("ssh");
        ((NewConnectionViewModel)dialog.DataContext!).IsAgentDraft.Should().BeFalse();
        dialog.Close();
    }

    [AvaloniaFact]
    public void NewConnection_ForAProtocol_StartsWithIt()
    {
        using var host = Host();
        var file = host.Window.FindControl<Menu>("MainMenu")!.Items.OfType<MenuItem>().First();
        var item = file.Items.OfType<MenuItem>().SelectMany(i => i.Items.OfType<MenuItem>()).Single(i => i.Header as string == "_RDP…");
        if (item.Command is { } command) command.Execute(item.CommandParameter);
        else item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        var dialog = Dialog<NewConnectionWindow>(host);
        Protocol(dialog).Should().Be("rdp");
        dialog.Close();
    }

    [AvaloniaFact]
    public void TheTreesOwnMenu_OpensNewConnection()
    {
        using var host = Host();
        ChooseFromTheTreesMenu(host, "New Connection…");
        var connection = Dialog<NewConnectionWindow>(host);
        Protocol(connection).Should().Be("ssh");
        connection.Close();
    }

    [AvaloniaFact]
    public void AnAgentsDraft_FillsInTheDialog()
    {
        using var host = Host();
        var draft = new NewConnectionDraft("vnc", "from an agent", "box");
        var dialog = host.Window.Connections.NewConnectionDialog(protocolId: null, draft)!;

        var vm = (NewConnectionViewModel)dialog.DataContext!;
        (vm.IsAgentDraft, vm.Name, vm.Host, Protocol(dialog)).Should().Be((true, "from an agent", "box", "vnc"));
        new MainWindow().Connections.NewConnectionDialog(protocolId: null, draft).Should().BeNull("it has no view model yet");
    }

    [AvaloniaFact]
    public void Edit_OpensTheDialogThatFits_OverTheMainWindow()
    {
        using var host = Host();
        host.Vm.ConnectionTree.RequestEdit(new ConnectionProfile { Name = "screen", ProtocolId = "vnc" });
        var connection = Dialog<NewConnectionWindow>(host);
        (((NewConnectionViewModel)connection.DataContext!).Name, Protocol(connection)).Should().Be(("screen", "vnc"));
        connection.Close();
        host.Settle();

        host.Vm.ConnectionTree.RequestEdit(new ConnectionProfile { Name = "work", ProtocolId = "", IsFolder = true });
        var folder = Dialog<EditFolderWindow>(host);
        ((EditFolderViewModel)folder.DataContext!).Name.Should().Be("work");
        folder.Close();
    }

    [AvaloniaTheory]
    [InlineData("OK", "new name")]
    [InlineData("Cancel", "old name")]
    public void Rename_OpensOverTheMainWindow_AndSavesOnlyIfConfirmed(string answer, string name)
    {
        using var host = Host();
        var profile = new ConnectionProfile { Name = "old name", ProtocolId = "ssh" };
        host.Vm.ConnectionTree.RequestRename(profile);
        var dialog = Dialog<RenameWindow>(host);
        ((RenameViewModel)dialog.DataContext!).Name = "new name";
        Press(host, dialog, answer);

        profile.Name.Should().Be(name);
        _saved.Should().HaveCount(answer == "OK" ? 1 : 0);
        host.Window.OwnedWindows.Should().BeEmpty();
    }

    // ----- New folder -----

    [AvaloniaTheory]
    [InlineData("  servers ", "OK", "servers")]
    [InlineData("  ", "OK", null)]
    [InlineData("servers", "Cancel", null)]
    public void NewFolder_IsSavedByItsTrimmedName_UnlessCancelledOrBlank(string typed, string answer, string? saved)
    {
        using var host = Host();
        ChooseFromTheTreesMenu(host, "New Folder…");
        var dialog = Dialog<InputDialog>(host);
        dialog.Title.Should().Be("New Folder");
        dialog.FindControl<TextBox>("InputBox")!.Text = typed;
        Press(host, dialog, answer);

        if (saved is null) _saved.Should().BeEmpty();
        else _saved.Should().ContainSingle().Which.Should().Match<ConnectionProfile>(p => p.Name == saved && p.IsFolder && p.ProtocolId == "");
    }

    // ----- Quick connect -----

    private static List<string> Opened(MainWindowHost host)
    {
        // The tree asks this first, whichever way the connection is started, so nothing has to be opened.
        var asked = new List<string>();
        host.Vm.ConnectionTree.ConfirmBeforeConnect = protocol =>
        {
            asked.Add(protocol);
            return Task.FromResult(false);
        };
        return asked;
    }

    [AvaloniaTheory]
    [InlineData("Connect", 1)]
    [InlineData("Cancel", 0)]
    public void QuickConnect_OpensOverTheMainWindow_AndConnectsOnlyIfConfirmed(string answer, int opened)
    {
        using var host = Host();
        var connects = Opened(host);
        host.Choose("action.connection.quick");
        var dialog = Dialog<QuickConnectWindow>(host);
        dialog.FindControl<TextBox>("InputBox")!.Text = "vnc://box";
        host.Settle();
        Press(host, dialog, answer);

        connects.Should().Equal(Enumerable.Repeat("vnc", opened));
        host.Vm.ConnectionError.Should().BeNull();
    }

    private static KeyEventArgs Key(TextBox box, Key key)
    {
        var e = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = box };
        box.RaiseEvent(e);
        return e;
    }

    [AvaloniaFact]
    public void TheQuickConnectBox_ConnectsOnEnter_AndIsThenEmptied()
    {
        using var host = Host();
        var connects = Opened(host);
        var box = host.Window.FindControl<TextBox>("QuickConnectInput")!;
        box.Text = " me@box ";

        Key(box, Avalonia.Input.Key.A);
        host.Settle();
        connects.Should().BeEmpty();

        Key(box, Avalonia.Input.Key.Enter).Handled.Should().BeTrue();
        host.Settle();
        connects.Should().Equal("ssh");
        box.Text.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void TheQuickConnectBox_KeepsWhatItCannotRead_AndSaysWhy()
    {
        using var host = Host();
        var connects = Opened(host);
        var box = host.Window.FindControl<TextBox>("QuickConnectInput")!;

        box.Text = "  ";
        Key(box, Avalonia.Input.Key.Enter);
        host.Settle();
        host.Vm.ConnectionError.Should().BeNull();

        box.Text = "nonsense://box";
        Key(box, Avalonia.Input.Key.Enter).Handled.Should().BeTrue();
        host.Settle();
        host.Vm.ConnectionError.Should().Be(QuickConnectViewModel.Parse("nonsense://box").Error).And.NotBeNull();
        box.Text.Should().Be("nonsense://box");
        connects.Should().BeEmpty();
    }

    // ----- New local shell -----

    [AvaloniaFact]
    public void NewLocalShell_OpensOneDirectly_AndSaysSoUntilItHas()
    {
        var opening = new TaskCompletionSource<IProtocolSession>();
        ConnectionProfile? opened = null;
        _sessions.Setup(s => s.OpenDirectAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => opened = p).Returns(opening.Task);
        using var host = Host();
        host.Choose("action.shell.new");

        (opened!.Name, opened.ProtocolId).Should().Be(("Local Shell", "local-shell"));
        host.Vm.ConnectingStatus.Should().StartWith("Starting local shell");

        opening.SetResult(new FakeSession());
        host.Settle();
        host.Vm.HasConnectingStatus.Should().BeFalse();
        _saved.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void NewLocalShell_ThatFails_ShowsWhy()
    {
        _sessions.Setup(s => s.OpenDirectAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no shell here"));
        using var host = Host();
        host.Choose("action.shell.new");
        host.Vm.ConnectionError.Should().Be("no shell here");
        host.Vm.HasConnectingStatus.Should().BeFalse();
    }

    // ----- The warning about an old FreeRDP -----

    [AvaloniaTheory]
    [InlineData("Connect Anyway", false, true)]
    [InlineData("Connect Anyway", true, true)]
    [InlineData("Cancel", true, false)]
    public async Task AnOldFreeRdp_IsWarnedAbout_OverTheMainWindow(string answer, bool dismiss, bool connects)
    {
        var settings = new AppSettings();
        using var host = Host(settings);

        var allowed = host.Vm.ConnectionTree.ConfirmBeforeConnect!("rdp");
        var dialog = Dialog<OldFreeRdpWarningDialog>(host);
        dialog.FindControl<CheckBox>("DismissBox")!.IsChecked = dismiss;
        Press(host, dialog, answer);

        (await allowed).Should().Be(connects);
        settings.DismissedOldFreeRdpWarning.Should().Be(connects && dismiss);
        _freeRdpSaves.Should().Be(connects && dismiss ? 1 : 0);
    }

    [AvaloniaFact]
    public async Task OtherProtocols_AreNotWarnedAbout()
    {
        using var host = Host(new AppSettings());
        (await host.Vm.ConnectionTree.ConfirmBeforeConnect!("vnc")).Should().BeTrue();
        host.Window.OwnedWindows.Should().BeEmpty();
    }

    /// <summary>A connect can ask from another thread, and the warning can be dismissed before its turn comes.</summary>
    [AvaloniaFact]
    public async Task AWarningDismissedMeanwhile_IsNotShown()
    {
        var settings = new AppSettings();
        using var host = Host(settings);

        var allowed = Task.Run(() => host.Vm.ConnectionTree.ConfirmBeforeConnect!("rdp"), TestContext.Current.CancellationToken);
        // This thread is the window's, so the question waits for it.
        SpinWait.SpinUntil(() => Dispatcher.UIThread.HasJobsWithPriority(DispatcherPriority.Default), TimeSpan.FromSeconds(5)).Should().BeTrue();
        settings.DismissedOldFreeRdpWarning = true;
        host.Settle();

        host.Window.OwnedWindows.Should().BeEmpty();
        (await allowed).Should().BeTrue();
    }
}
