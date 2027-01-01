using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.McpBridge;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.Themes;
using PolyTerm.App.Updates;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;

namespace PolyTerm.App;

/// <summary>Avalonia application entry point: builds the DI container, applies the saved theme, and starts the MCP bridge.</summary>
public sealed partial class App : Application
{
    /// <summary>DI container for the whole app, built in <see cref="OnFrameworkInitializationCompleted"/> once the desktop lifetime is known.</summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>App settings loaded once from disk at process start (see <see cref="AppSettings.Load"/>).</summary>
    internal static AppSettings Settings { get; } = AppSettings.Load();

    /// <summary>The toolbar layouts in <see cref="Settings"/>. Changing one rebuilds that toolbar while the app runs.</summary>
    internal static ToolbarLayoutStore Toolbars { get; } = new(Settings, Settings.Save);

    /// <summary>Loads the app's XAML (App.axaml) and starts what applies to every menu.</summary>
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        MenuKeyboardStart.Register();
    }

    /// <summary>
    /// Builds the service provider, applies the saved theme, shows the main window
    /// and then starts the MCP named-pipe bridge (desktop lifetime only).
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime starting && DataFolderProblem() is { } problem)
        {
            // Nothing else can start without it: no settings, no connections, no log (issue #751).
            Console.Error.WriteLine(problem);
            starting.Exit += (_, e) => e.ApplicationExitCode = 1;
            starting.MainWindow = new StartupErrorWindow(problem);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        ApplyTerminalFontResource();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Services = AppCompositionRoot.BuildServiceProvider();
            // Before any window: it has to open in the saved theme, and the icon sets and themes load with a
            // logger behind them (issues #450, #452).
            StartThemes(Services.GetRequiredService<ILoggerFactory>());

            // Anything this run's vault does by itself at start-up, such as Bitwarden's "Remember this device"
            // login: fire-and-forget, never blocks startup. The vault item says how it went in the status bar
            // (issue #488), keeping the notice until the window is up.
            _ = Services.GetRequiredService<Vault.VaultStatusMonitor>().ReportStartUpAsync();

            // Start USB COM port polling before MainViewModel/ConnectionTreeViewModel are constructed,
            // so the sidebar's first render already has a chance to see IComPortWatcher.CurrentPorts
            // populated (the first poll is async/non-blocking, so this isn't a hard guarantee - it can
            // still pop in a few hundred ms late).
            Services.GetRequiredService<ComPortWatcherService>().Start();

            var mainWindow = new MainWindow
            {
                DataContext = Services.GetRequiredService<MainViewModel>(),
            };
            desktop.MainWindow = mainWindow;

            // The MCP pipe, for polyterm-mcp and "polyterm attach". Only once the window is open: a session opened before
            // that gets no tab, and its terminal stays empty. An agent that started PolyTerm calls at once (issue #195).
            var bridge = Services.GetRequiredService<McpBridgeService>();
            mainWindow.Opened += StartBridge;
            void StartBridge(object? sender, EventArgs e)
            {
                mainWindow.Opened -= StartBridge;
                bridge.Start();
            }

            if (OperatingSystem.IsMacOS())
                InstallMacAppMenu(this);

            // Asks once whether PolyTerm may check for updates, and checks if it may (issues #685, #687). Posted, so
            // that the window has its final size and place before the question is centred on it.
            var quitting = new CancellationTokenSource();
            mainWindow.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
                () => mainWindow.Updates.StartUpdateChecks(
                    Services.GetRequiredService<UpdateChecker>(), FailedUpdate.Message(desktop.Args ?? []), quitting.Token),
                Avalonia.Threading.DispatcherPriority.Background);

            // Before the other Exit handlers, so that it also covers one that gets stuck (issue #797).
            desktop.Exit += (_, e) => ExitWatchdog.Start(
                Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ExitWatchdog)), () => e.ApplicationExitCode);

            // Everything is stopped on Exit and not on ShutdownRequested, which is raised before the main window
            // asks about open sessions: PolyTerm stays open if the answer is no (issue #701).
            desktop.Exit += (_, _) =>
            {
                Services.GetRequiredService<ComPortWatcherService>().Stop();
                // Stops PolyTerm's own bundled X server (issue #76) if one was ever started this run. A no-op on
                // every platform except Windows. It's killed before the first await, so nothing has to wait here.
                _ = Services.GetRequiredService<IBundledX11ServerProvider>().StopAsync();
                // Waits (bounded) for the bridge's pipe loops to dispose their pipes. On macOS/Linux the pipe's
                // socket file would be left behind otherwise (issue #226).
                Services.GetRequiredService<McpBridgeService>().Dispose();
            };
            desktop.Exit += (_, _) => quitting.Cancel();
            // In the log, tells a normal quit apart from a crash or a kill (issue #366).
            desktop.Exit += (_, e) => Services.GetRequiredService<ILogger<App>>()
                .LogInformation("PolyTerm is exiting with code {ExitCode}.", e.ApplicationExitCode);
            // Last, as it also runs what the closing windows left for later (issue #925).
            desktop.Exit += (_, _) => LinuxWebExit.CloseBrowsers();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Why there's no data folder, for the user, or null when it's there.</summary>
    private static string? DataFolderProblem()
    {
        try
        {
            _ = AppPaths.ConfigDirectory;
            return null;
        }
        catch (DataFolderException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Fills the macOS app menu (the one titled "PolyTerm", issue #307) with About PolyTerm. Avalonia
    /// appends the standard Services, Hide, Hide Others, Show All and Quit (⌘Q) items after it.
    /// </summary>
    /// <remarks>
    /// By this point Avalonia has already put its own default app menu (with "About Avalonia", which
    /// opens Avalonia's About dialog) on the Application, and its menu exporter doesn't pick up a
    /// replacement menu set afterwards. It does follow changes to the menu's items, so only the About
    /// item of the existing menu is swapped. The rest of that menu is Avalonia's Services, Hide,
    /// Show All and Quit items and must stay. A new menu is only set when none exists yet.
    /// </remarks>
    internal static void InstallMacAppMenu(Application app)
    {
        var about = new NativeMenuItem("About PolyTerm");
        about.Click += (_, _) =>
        {
            if ((app.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner)
                _ = new AboutWindow().ShowDialog(owner);
        };

        if (NativeMenu.GetMenu(app) is { } existing)
        {
            var avaloniaAbout = existing.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(i => i.Header?.StartsWith("About ", StringComparison.Ordinal) == true);
            if (avaloniaAbout is not null)
                existing.Items[existing.Items.IndexOf(avaloniaAbout)] = about;
            else
                existing.Items.Insert(0, about);
        }
        else
        {
            NativeMenu.SetMenu(app, new NativeMenu { Items = { about } });
        }
    }

    /// <summary>Raised after <see cref="SetTerminalAppearance"/> changes terminal appearance, so open terminal tabs can pick it up.</summary>
    internal static event EventHandler? TerminalAppearanceChanged;

    /// <summary>Bumped by every <see cref="SetTerminalAppearance"/> call, so a surface can tell whether it already has the current appearance.</summary>
    internal static int TerminalAppearanceVersion { get; private set; }

    /// <summary>App resource key for the terminal font family, used by the session tab headers.</summary>
    internal const string TerminalFontResourceKey = "TerminalFontFamily";

    /// <summary>
    /// Persists the terminal appearance (null family/scheme = per-OS default font / default scheme) and applies it
    /// to every open terminal and tab header.
    /// </summary>
    internal static void SetTerminalAppearance(string? family, double size, string? colorScheme, string cursorStyle)
    {
        Settings.TerminalFontFamily  = family;
        Settings.TerminalFontSize    = size;
        Settings.TerminalColorScheme = colorScheme;
        Settings.TerminalCursorStyle = cursorStyle;
        Settings.Save();
        ApplyTerminalFontResource();
        TerminalAppearanceVersion++;
        TerminalAppearanceChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Raised after <see cref="SetTerminalCopyOnSelect"/>, so open terminal tabs can pick the setting up.</summary>
    internal static event EventHandler? TerminalCopyOnSelectChanged;

    /// <summary>
    /// Persists the copy-on-select setting and applies it to every open terminal. Separate from
    /// <see cref="TerminalAppearanceChanged"/>, which re-applies the saved font size and would undo a tab's own zoom.
    /// </summary>
    internal static void SetTerminalCopyOnSelect(bool enabled)
    {
        Settings.TerminalCopyOnSelect = enabled;
        Settings.Save();
        TerminalCopyOnSelectChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Persists the keep-ended-tabs setting (issue #351). Nothing needs telling: the main window's view model is
    /// given the new value by the caller, and reads it when a session ends.
    /// </summary>
    internal static void SetKeepEndedTabsOpen(bool enabled)
    {
        Settings.KeepEndedTabsOpen = enabled;
        Settings.Save();
    }

    /// <summary>Persists the ask-before-quitting setting (issue #701). The main window reads it when it closes.</summary>
    internal static void SetAskBeforeQuitting(bool enabled)
    {
        Settings.AskBeforeQuitting = enabled;
        Settings.Save();
    }

    /// <summary>Persists whether <c>polyterm-mcp</c> may start PolyTerm (issue #195), which reads it from the file.</summary>
    internal static void SetStartForAgents(bool enabled)
    {
        Settings.StartForAgents = enabled;
        Settings.Save();
    }

    /// <summary>Publishes the resolved terminal font as <see cref="TerminalFontResourceKey"/> so tab headers can bind it with DynamicResource.</summary>
    internal static void ApplyTerminalFontResource()
    {
        if (Current is null) return;
        Current.Resources[TerminalFontResourceKey] = PolyTerm.App.Surfaces.Terminal.TerminalFonts.Resolve(Settings.TerminalFontFamily);
    }

    /// <summary>The themes, and which one is in use (issue #452). Set at startup, before any window.</summary>
    internal static ThemeManager Themes { get; private set; } = null!;

    /// <summary>The themes in the data folder (issue #561). Set with <see cref="Themes"/>.</summary>
    internal static InstalledThemes InstalledThemes { get; private set; } = null!;

    /// <summary>The terminal colour schemes in the data folder (issue #673). Set at startup, before the themes.</summary>
    internal static InstalledSchemes? InstalledSchemes { get; private set; }

    /// <summary>
    /// Every terminal colour scheme, built in and installed (issue #673). Only the built-in ones until startup has
    /// loaded the installed ones, and in tests unless one sets it.
    /// </summary>
    internal static TerminalSchemes TerminalSchemes { get; set; } = TerminalSchemes.BuiltInOnly;

    /// <summary>
    /// Replaces the scheme list, after a scheme was installed or removed (issue #674), and has every open terminal
    /// pick its scheme again: a terminal whose chosen scheme, or whose theme's, has just been installed now shows it,
    /// and one whose scheme was removed shows the default. Nothing is saved; settings keep the names.
    /// </summary>
    /// <remarks>
    /// Raises <see cref="TerminalSchemesChanged"/> and not <see cref="TerminalAppearanceChanged"/>, which re-applies
    /// the saved font size and would undo every tab's own zoom.
    /// </remarks>
    internal static void SetTerminalSchemes(TerminalSchemes schemes)
    {
        TerminalSchemes = schemes;
        TerminalSchemesChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Raised after <see cref="SetTerminalSchemes"/>, so open terminals and Manage Themes can look their schemes up again.</summary>
    internal static event EventHandler? TerminalSchemesChanged;

    private void StartThemes(ILoggerFactory loggers)
    {
        // First, so that the themes are read knowing which schemes there are.
        InstalledSchemes = new InstalledSchemes(InstalledSchemes.DefaultFolder, loggers.CreateLogger<InstalledSchemes>());
        TerminalSchemes = new TerminalSchemes(InstalledSchemes.Load());

        IconLibrary.Initialise(loggers.CreateLogger(typeof(IconLibrary)));
        var baseColors = ThemeBase.FromApplication(this);
        var builtIn = BuiltInThemes.Load(baseColors, loggers.CreateLogger(typeof(BuiltInThemes)));
        InstalledThemes = new InstalledThemes(InstalledThemes.DefaultFolder, baseColors, loggers.CreateLogger<InstalledThemes>());
        Themes = new ThemeManager(this, [.. builtIn, .. InstalledThemes.Load()],
            () => PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark,
            loggers.CreateLogger<ThemeManager>());
        Themes.Apply(Settings.ThemeId, Settings.ThemeVariant);
        // Avalonia follows the system by itself only for its own Dark and Light, not for a theme's variants.
        if (PlatformSettings is { } platform)
            platform.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(Themes.SystemColoursChanged);

        Font = new InterfaceFont(this, logger: loggers.CreateLogger<InterfaceFont>());
        ApplyInterfaceFont();
        // Every switch, whatever made it: the menu, the palette, Manage Themes, or an update to the theme in use.
        Themes.Changed += (_, _) => ApplyInterfaceFont();
    }

    /// <summary>The UI's font (issue #528). Set with <see cref="Themes"/>.</summary>
    internal static InterfaceFont Font { get; private set; } = null!;

    /// <summary>Saves the user's own UI font and size (null for "Match theme"), and applies them.</summary>
    internal static void SetInterfaceFont(string? family, double? size)
    {
        Settings.InterfaceFontFamily = family;
        Settings.InterfaceFontSize = size;
        Settings.Save();
        ApplyInterfaceFont();
    }

    private static void ApplyInterfaceFont() =>
        Font.Apply(Themes.Current.Font, Settings.InterfaceFontFamily, Settings.InterfaceFontSize);

    /// <summary>Switches to a theme from <see cref="Themes"/> while the app runs, and saves the choice.</summary>
    internal static void ChooseTheme(string themeId)
    {
        Settings.ThemeId = themeId;
        Themes.Apply(themeId, Settings.ThemeVariant);
        Settings.Save();
    }

    /// <summary>
    /// Saves the Dark, Light or System Default choice and applies it. A theme with only one variant has no
    /// such choice, so this does nothing while one is in use.
    /// </summary>
    internal static void ChooseAppearance(string appearance)
    {
        if (!Themes.Current.HasBothVariants) return;
        Settings.ThemeVariant = appearance;
        // The theme in use rather than the saved ID, which may name a theme this version doesn't have.
        Themes.Apply(Themes.Current.Id, appearance);
        Settings.Save();
    }
}
