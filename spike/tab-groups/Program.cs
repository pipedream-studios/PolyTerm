using System.Text.Json;
using Avalonia; using Avalonia.Controls; using Avalonia.Headless; using Avalonia.Input; using Avalonia.Markup.Xaml;
using Avalonia.Media; using Avalonia.Styling; using Avalonia.Themes.Fluent; using Avalonia.Threading; using Avalonia.VisualTree;
using Moq; using PolyTerm.App.Serial; using PolyTerm.App.Surfaces.Terminal; using PolyTerm.App.ViewModels; using PolyTerm.App.Views; using PolyTerm.Engine;

AppBuilder.Configure<A>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var outDir = args[0];
void Check(string what, bool ok) => Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
void Jobs() { for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }

foreach (var dark in new[] { args[1] == "dark" })
{
    Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
    var store = new Mock<IProfileStore>();
    store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
    var mgr = new Mock<ISessionManager>(); mgr.Setup(m => m.ActiveSessions).Returns([]);
    var vm = new MainViewModel(mgr.Object, new ConnectionTreeViewModel(store.Object, mgr.Object, Mock.Of<IProtocolRegistry>(), Mock.Of<IComPortWatcher>(w => w.CurrentPorts == new List<PolyTerm.Protocols.Serial.DetectedComPort>())));
    var w = new MainWindow { Width = 1200, Height = 420 };
    w.FindControl<Grid>("MainContentGrid")!.DataContext = vm;
    w.Show();
    foreach (var n in new[] { "web-1", "scratch", "web-2", "db-1", "staging-1", "laptop", "staging-2", "client-gw" })
        vm.Tabs.Add(new SessionTabViewModel(new S(n)));
    vm.ActiveTab = vm.Tabs[2]; Jobs();
    var tc = w.GetVisualDescendants().OfType<TabControl>().First();
    TerminalSurface Surf() => tc.GetVisualDescendants().OfType<TerminalSurface>().First();
    TabItem Item(string n) => tc.GetVisualDescendants().OfType<TabItem>().First(i => ((SessionTabViewModel)i.DataContext!).Title == n);
    SessionTabViewModel T(string n) => vm.Tabs.First(t => t.Title == n);
    var h0 = Item("web-1").Bounds.Height;
    var before = vm.ActiveTab; var surf = Surf();
    var changes = 0; vm.PropertyChanged += (_, e) => { if (e.PropertyName == "ActiveTab") changes++; };
    var prod = new TabGroup { Name = "prod", Color = "Red" }; var stg = new TabGroup { Name = "staging", Color = "Teal" };
    vm.SetGroup(T("web-1"), prod);
    vm.SetGroup(T("web-2"), prod); Jobs();   // moves the ACTIVE tab
    Console.WriteLine($"--- {(dark ? "dark" : "light")}  order: {string.Join(" ", vm.Tabs.Select(t => t.Title))}");
    Check("moving the active tab keeps it active", vm.ActiveTab == before && tc.SelectedItem == before);
    Console.WriteLine($"      ActiveTab changed {changes} time(s) during the move; surface kept: {ReferenceEquals(surf, Surf())}");
    surf = Surf(); changes = 0;
    vm.SetGroup(T("staging-1"), stg); vm.SetGroup(T("staging-2"), stg); vm.SetGroup(T("db-1"), prod); Jobs();
    Check("moving other tabs keeps the active tab and its terminal", vm.ActiveTab == before && changes == 0 && ReferenceEquals(surf, Surf()));
    Check($"tab height unchanged ({h0} -> {Item("web-1").Bounds.Height})", h0 == Item("web-1").Bounds.Height);
    void Shot(string n) { Jobs(); w.CaptureRenderedFrame()!.Save(Path.Combine(outDir, $"{n}-{(dark ? "dark" : "light")}.png")); }
    Shot("one-row");
    void Click(Visual v, Point? at = null) { var p = v.TranslatePoint(at ?? new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), w)!.Value; w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); Jobs(); }
    Click(Item("staging-2")); Check("click selects a grouped tab", vm.ActiveTab == T("staging-2"));
    var chip = Item("staging-1").GetVisualDescendants().OfType<Border>().First(b => b.Name == "GroupChip");
    Click(chip); Check("click on the group name selects the first tab", vm.ActiveTab == T("staging-1"));
    void Focused(string what, Action act)
    {
        vm.ActiveTab = T("staging-2"); Jobs(); var f = Surf(); f.Focus(); Jobs();
        var had = f.IsKeyboardFocusWithin; act(); Jobs(); var now = Surf();
        Console.WriteLine($"      {what}: focus before {had}, after {now.IsKeyboardFocusWithin}, control kept {ReferenceEquals(f, now)}, active kept {vm.ActiveTab == T("staging-2")}, focus is on {w.FocusManager?.GetFocusedElement()?.GetType().Name ?? "nothing"}");
    }
    Focused("close a tab to the left (as today)", () => vm.Tabs.Remove(T("scratch")));
    Focused("move a left tab to the right end", () => vm.SetGroup(T("db-1"), null));
    Focused("regroup the active tab", () => vm.SetGroup(T("staging-2"), prod));
    vm.SetGroup(T("staging-2"), stg); vm.SetGroup(T("db-1"), prod); Jobs();
    var first = T("web-1"); vm.Tabs.Remove(first); vm.SetGroup(T("web-2"), prod); Jobs();
    Check("closing the first tab hands the name to the next", vm.Tabs.First(t => t.Group == prod).IsFirstInGroup && vm.Tabs.Count(t => t.IsFirstInGroup) == 2);
    for (var i = 3; i < 17; i++) { var t = new SessionTabViewModel(new S($"web-{i}")); vm.Tabs.Add(t); vm.SetGroup(t, prod); }
    vm.ActiveTab = T("web-13"); Shot("split");
    Console.WriteLine($"      rows: {string.Join(" | ", vm.Tabs.GroupBy(t => Item(t.Title).Bounds.Y).Select(g => string.Join(" ", g.Select(t => t.Title))))}");
    w.OpenSessions = () => 0; w.Close(); Jobs();
}

public sealed class A : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add((IResourceProvider)AvaloniaXamlLoader.Load(new Uri("avares://PolyTerm/Themes/Tokens.axaml")));
    }
}
sealed class Ch : ITerminalChannel
{
    public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived { add { } remove { } }
    public string TerminalType => "xterm-256color";
    public ValueTask SendInputAsync(ReadOnlyMemory<byte> d, CancellationToken ct = default) => default;
    public ValueTask ResizeAsync(int c, int r, CancellationToken ct = default) => default;
}
sealed class S(string name) : IProtocolSession
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectionProfile Profile { get; } = new() { Name = name, ProtocolId = "ssh" };
    public SessionState State => SessionState.Connected;
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged { add { } remove { } }
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred { add { } remove { } }
    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ITerminalChannel? Terminal { get; } = new Ch();
    public IFileTransferChannel? FileTransfer => null; public IFramebufferChannel? Framebuffer => null; public ITunnelManager? Tunnels => null;
    public INativeHostChannel? NativeHost => null; public IWebChannel? Web => null;
    public ValueTask DisposeAsync() => default;
}
