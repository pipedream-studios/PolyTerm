using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Macros;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Regression tests for row context menus inside <see cref="ListBox"/> item templates (issue #642).
/// Opening a menu via <c>Grid.ContextMenu</c> leaves <see cref="ContextMenu.PlacementTarget"/> null
/// in Avalonia (it sets the internal popup's target instead), while the menu and its
/// <see cref="MenuItem"/>s inherit the row's <see cref="Control.DataContext"/>.
/// </summary>
public sealed class RowContextMenuTests
{
    private static void OpenAndClickMenuItem(Window window, Grid rowGrid, string header)
    {
        var menu = rowGrid.ContextMenu;
        menu.Should().NotBeNull("the row grid should define a ContextMenu");

        rowGrid.RaiseEvent(new ContextRequestedEventArgs());
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        menu!.IsOpen.Should().BeTrue("ContextRequested should open the row's ContextMenu");

        var item = menu.Items.OfType<MenuItem>().Single(m => m.Header?.ToString() == header);
        var center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window);
        center.Should().NotBeNull("the open MenuItem should be laid out in the window's overlay layer");

        window.MouseMove(center!.Value);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static Grid FindRowGrid(Visual root, object dataContext) =>
        root.GetVisualDescendants().OfType<Grid>()
            .Single(g => ReferenceEquals(g.DataContext, dataContext));

    // ----- MacrosWindow -----

    [AvaloniaFact]
    public void MacrosWindow_RightClickDelete_RemovesTargetedMacroAndPersists()
    {
        var first  = new MacroDefinition { Name = "first",  Body = "echo first" };
        var second = new MacroDefinition { Name = "second", Body = "echo second" };
        var saved  = new List<IReadOnlyList<MacroDefinition>>();
        var vm     = new MacrosViewModel([first, second], list => saved.Add(list));

        ThemeTestHost.FluentApp();
        var window = new MacrosWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var rowGrid = FindRowGrid(window, first);
            rowGrid.Background.Should().Be(Brushes.Transparent,
                "a transparent background ensures right-clicking empty space on the row opens the context menu");

            OpenAndClickMenuItem(window, rowGrid, "Delete");

            vm.Macros.Should().ContainSingle().Which.Should().BeSameAs(second);
            saved.Should().ContainSingle().Which.Should().ContainSingle().Which.Should().BeSameAs(second);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MacrosWindow_RightClickEdit_ThenDelete_UpdatesAndRemovesTheMacro()
    {
        var first  = new MacroDefinition { Name = "first",  Body = "echo first" };
        var second = new MacroDefinition { Name = "second", Body = "echo second" };
        var saved  = new List<IReadOnlyList<MacroDefinition>>();
        var vm     = new MacrosViewModel([first, second], list => saved.Add(list));

        ThemeTestHost.FluentApp();
        var window = new MacrosWindow { DataContext = vm };
        // Override after DataContext assignment so OnDataContextChanged doesn't replace our stub.
        MacroDefinition? editedInput = null;
        var replacement = new MacroDefinition { Id = first.Id, Name = "first-edited", Body = "echo edited" };
        vm.EditMacroAsync = existing =>
        {
            editedInput = existing;
            return Task.FromResult<MacroDefinition?>(replacement);
        };

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            OpenAndClickMenuItem(window, FindRowGrid(window, first), "Edit…");

            editedInput.Should().BeSameAs(first);
            vm.Macros.Should().Equal(replacement, second);
            saved.Should().HaveCount(1);

            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Right-clicking the edited macro should now resolve the replacement instance.
            OpenAndClickMenuItem(window, FindRowGrid(window, replacement), "Delete");

            vm.Macros.Should().ContainSingle().Which.Should().BeSameAs(second);
            saved.Should().HaveCount(2);
            saved[1].Should().ContainSingle().Which.Should().BeSameAs(second);
        }
        finally
        {
            window.Close();
        }
    }

    // ----- TunnelsWindow -----

    [AvaloniaFact]
    public void TunnelsWindow_RightClickEditAndDelete_OperateOnTargetedTunnel()
    {
        var first  = new TunnelDefinition { Name = "web", Kind = TunnelKind.Local, BindPort = 8080, DestinationHost = "127.0.0.1", DestinationPort = 80 };
        var second = new TunnelDefinition { Name = "db",  Kind = TunnelKind.Local, BindPort = 5432, DestinationHost = "127.0.0.1", DestinationPort = 5432 };
        var vm     = new TunnelsViewModel([first, second]);

        ThemeTestHost.FluentApp();
        var window = new TunnelsWindow { DataContext = vm };
        TunnelDefinition? editedInput = null;
        var replacement = new TunnelDefinition { Name = "web-tls", Kind = TunnelKind.Local, BindPort = 8443, DestinationHost = "127.0.0.1", DestinationPort = 443 };
        vm.EditTunnelAsync = existing =>
        {
            editedInput = existing;
            return Task.FromResult<TunnelDefinition?>(replacement);
        };

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var rowGrid = FindRowGrid(window, first);
            rowGrid.Background.Should().Be(Brushes.Transparent);

            OpenAndClickMenuItem(window, rowGrid, "Edit…");

            editedInput.Should().BeSameAs(first);
            vm.Tunnels.Should().Equal(replacement, second);

            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            OpenAndClickMenuItem(window, FindRowGrid(window, replacement), "Delete");

            vm.Tunnels.Should().ContainSingle().Which.Should().BeSameAs(second);
        }
        finally
        {
            window.Close();
        }
    }

    // ----- SftpBrowserView -----

    private sealed class RecordingFileTransferChannel(IReadOnlyList<RemoteFileInfo> entries) : IFileTransferChannel
    {
        public string InitialDirectory => "/home/user";
        public List<string> DeleteCalls { get; } = [];
        public List<(string Source, string Destination)> RenameCalls { get; } = [];
        public List<(string Path, string Permissions)> ChmodCalls { get; } = [];

        public Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(entries);

        public Task DownloadAsync(string remotePath, Stream local, IProgress<TransferProgress>? progress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task UploadAsync(Stream local, string remotePath, IProgress<TransferProgress>? progress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(string remotePath, CancellationToken ct = default)
        {
            DeleteCalls.Add(remotePath);
            return Task.CompletedTask;
        }

        public Task RenameAsync(string sourcePath, string destinationPath, CancellationToken ct = default)
        {
            RenameCalls.Add((sourcePath, destinationPath));
            return Task.CompletedTask;
        }

        public Task MkDirAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

        public Task<RemoteFileInfo?> StatAsync(string path, CancellationToken ct = default) =>
            Task.FromResult<RemoteFileInfo?>(null);

        public Task ChmodAsync(string path, string permissions, CancellationToken ct = default)
        {
            ChmodCalls.Add((path, permissions));
            return Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public async Task SftpBrowserView_RightClickMenu_DispatchesEditRenamePermissionsAndDeleteForTargetedEntry()
    {
        var remoteFile = new RemoteFileInfo { Name = "notes.txt", FullPath = "/home/user/notes.txt", IsDirectory = false };
        var channel    = new RecordingFileTransferChannel([remoteFile]);
        using var vm   = new SftpBrowserViewModel(channel);
        await Task.Yield();
        Dispatcher.UIThread.RunJobs();

        ThemeTestHost.FluentApp();
        var view = new SftpBrowserView { DataContext = vm };
        // Override after DataContext assignment so OnDataContextChanged doesn't replace our stubs.
        string? promptReply = null;
        var launched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PromptForNameAsync = (_, _) => Task.FromResult(promptReply);
        vm.ConfirmAsync       = (_, _) => Task.FromResult(true);
        vm.LaunchEditor       = path => launched.TrySetResult(path);

        var window = new Window { Width = 600, Height = 400, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var entry   = vm.Entries.Single(e => e.Name == "notes.txt");
            var rowGrid = FindRowGrid(window, entry);
            rowGrid.Background.Should().Be(Brushes.Transparent);

            OpenAndClickMenuItem(window, rowGrid, "Edit…");
            var editedPath = await launched.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Path.GetFileName(editedPath).Should().Be("notes.txt");

            // Drain IsBusy=false posted by EditInLocalEditorAsync's finally block before the next action.
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            entry = vm.Entries.Single(e => e.Name == "notes.txt");

            promptReply = "renamed.txt";
            OpenAndClickMenuItem(window, FindRowGrid(window, entry), "Rename…");
            channel.RenameCalls.Should().Equal(("/home/user/notes.txt", "/home/user/renamed.txt"));

            // NavigateAsync after RenameAsync rebuilds Entries, so re-fetch the row for the next click.
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            entry = vm.Entries.Single(e => e.Name == "notes.txt");

            promptReply = "600";
            OpenAndClickMenuItem(window, FindRowGrid(window, entry), "Permissions…");
            channel.ChmodCalls.Should().Equal(("/home/user/notes.txt", "600"));

            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            entry = vm.Entries.Single(e => e.Name == "notes.txt");

            OpenAndClickMenuItem(window, FindRowGrid(window, entry), "Delete");
            channel.DeleteCalls.Should().Equal("/home/user/notes.txt");
        }
        finally
        {
            window.Close();
        }
    }
}
