using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PolyTerm.App.Themes;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>
/// The real main window with its view model, menu bar and toolbars, as the app starts it. That takes the app's themes,
/// which are put back to none when this is disposed, as are its services. Needs Avalonia to be running
/// (<c>[AvaloniaFact]</c>).
/// </summary>
internal sealed class MainWindowHost : IDisposable
{
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly List<IProtocolSession> _open = [];
    private readonly bool _askBeforeQuitting = App.Settings.AskBeforeQuitting;

    public MainViewModel Vm { get; }
    public MainWindow Window { get; }

    /// <param name="services">What <see cref="App.Services"/> has in it. Null for nothing.</param>
    /// <param name="vault">The vault this run uses, for the status bar's item and the menu. Null for none.</param>
    /// <param name="keyring">The status bar's keyring item. Null for none.</param>
    public MainWindowHost(Action<IServiceCollection>? services = null, VaultStatusMonitor? vault = null, KeyringStatusMonitor? keyring = null)
    {
        var app = ThemeTestHost.FluentApp();
        Set(nameof(App.Themes), new ThemeManager(app, BuiltInThemes.Load(ThemeTestHost.Base(), new ListLogger()), () => true));
        var collection = new ServiceCollection();
        services?.Invoke(collection);
        Set(nameof(App.Services), collection.BuildServiceProvider());
        App.Settings.AskBeforeQuitting = true;

        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        _sessions.Setup(s => s.ActiveSessions).Returns(() => [.. _open]);
        _sessions.Setup(s => s.AcceptsBroadcast(It.IsAny<Guid>())).Returns<Guid>(id => _open.Any(s => s.SessionId == id));
        _sessions.Setup(s => s.BroadcastInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns<ReadOnlyMemory<byte>, IEnumerable<Guid>, CancellationToken>(async (data, ids, ct) =>
            {
                foreach (var session in _open.Where(s => ids.Contains(s.SessionId))) await session.Terminal!.SendInputAsync(data, ct);
            });
        Vm = new MainViewModel(_sessions.Object,
            new ConnectionTreeViewModel(store.Object, _sessions.Object, Mock.Of<IProtocolRegistry>(), new FakeComPortWatcher()),
            vault: vault, keyring: keyring);
        Window = new MainWindow { Width = 1200, Height = 500, DataContext = Vm };
        Window.Show();
        Settle();
    }

    /// <summary>Opens a session, in a tab of its own.</summary>
    /// <param name="files">What its SFTP panel shows. Null if it has none.</param>
    /// <returns>Its terminal, which keeps what is typed.</returns>
    public FakeTerminalChannel OpenTerminal(IFileTransferChannel? files = null)
    {
        var terminal = new FakeTerminalChannel();
        var session = new FakeSession { Terminal = terminal, FileTransfer = files };
        _open.Add(session);
        _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = session });
        Settle();
        return terminal;
    }

    /// <summary>The menu bar's item for an action, wherever in it that is.</summary>
    public MenuItem Item(string actionId) =>
        Below(Window.FindControl<Menu>("MainMenu")!).Single(i => MenuBarBuilder.GetActionId(i) == actionId);

    public void Choose(string actionId)
    {
        Item(actionId).Command!.Execute(null);
        Settle();
    }

    /// <summary>Presses the main toolbar's New button, which has no entry in the menu bar.</summary>
    public void PressNewConnection()
    {
        Window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "NewConnectionButton")
            .Command!.Execute(null);
        Settle();
    }

    private static IEnumerable<MenuItem> Below(ItemsControl menu) =>
        menu.Items.OfType<MenuItem>().SelectMany(i => Below(i).Prepend(i));

    public void Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    public void Dispose()
    {
        _open.Clear(); // So that it closes without asking.
        Window.Close();
        App.Settings.AskBeforeQuitting = _askBeforeQuitting;
        Set(nameof(App.Themes), null);
        Set(nameof(App.Services), null);
    }

    private static void Set(string property, object? value) =>
        typeof(App).GetProperty(property, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(null, value);
}
