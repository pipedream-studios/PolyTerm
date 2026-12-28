using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Serial;
using PolyTerm.App.Updates;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Protocols.LocalShell;
using PolyTerm.Protocols.RdpFreerdp;
using PolyTerm.Protocols.Serial;
using PolyTerm.Protocols.Ssh;
using PolyTerm.Protocols.Vnc;
using PolyTerm.Protocols.Telnet;
using PolyTerm.Protocols.Web;

namespace PolyTerm.App;

/// <summary>DI composition root for the whole app: registers the engine, protocol modules, MCP bridge, and view models.</summary>
internal static class AppCompositionRoot
{
    /// <summary>Builds the app's <see cref="IServiceProvider"/> — engine + SSH + local-shell protocols, the MCP bridge, and view models.</summary>
    public static IServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        // Information in Release, Debug in Debug builds; POLYTERM_LOG_LEVEL overrides either (issue #281).
        var logLevelOverride = Environment.GetEnvironmentVariable(AppLogLevel.EnvironmentVariable);
        var logLevel = AppLogLevel.Resolve(logLevelOverride, AppLogLevel.BuildDefault, out var logLevelInvalid);
        // The VNC library's Debug output floods the log and includes keystrokes, so it's filtered (issue #343).
        var vncKeystrokesOptedIn = AppLogFilters.IsOptedIn(Environment.GetEnvironmentVariable(AppLogFilters.VncKeystrokesVariable));
        // Also saved to a file, so an app started from Finder or the Start menu has a log (issue #366).
        var logDirectory = CrashLog.ResolveLogDirectory();
        var fileLog = FileLog.TryCreate(logDirectory, Environment.ProcessId);
        FileLog.SetCurrent(fileLog);
        var wlogLevel = Environment.GetEnvironmentVariable(FreeRdpLogLevels.LevelVariable);
        services.AddLogging(b => AppLogging.Configure(b, logLevel, vncKeystrokesOptedIn, fileLog, wlogLevel));

        // DatabasePath is routed through AppPaths.ConfigDirectory so the POLYTERM_DATA_DIR test-isolation
        // override (see AppPaths.ConfigDirectory's own doc comment) also redirects the connection-profile
        // vault, not just settings/macros.
        // Registered before the engine so TofuHostKeyPolicy picks it up: changed SSH host keys get an
        // interactive trust-once / trust-permanently / disconnect dialog instead of a flat rejection.
        // Shared with ConnectionTreeViewModel so concurrent connects queue all connect-time prompts one at a time.
        services.AddSingleton<ConnectPromptQueue>();
        services.AddSingleton<IHostKeyChangePrompt, HostKeyChangePromptService>();
        var databasePath = Path.Combine(AppPaths.ConfigDirectory, "PolyTerm.db");
        services.AddPolyTermEngine(new EngineOptions { DatabasePath = databasePath });
        // The external vault, if settings choose one; the OS keychain is registered by the engine either way.
        VaultRegistry.AddServices(services, App.Settings, databasePath);
        services.AddPolyTermSsh();
        services.AddPolyTermLocalShell();
        services.AddPolyTermRdpFreerdp();
        services.AddPolyTermWeb();
        services.AddPolyTermTelnet();
        services.AddPolyTermSerial();
        services.AddPolyTermVnc();

        // Linux uses the distribution's FreeRDP; warn before RDP connects if it is old (issue #811).
        services.AddSingleton(sp => new LinuxFreeRdpVersionCheck(
            App.Settings, App.Settings.Save, OperatingSystem.IsLinux(), FreeRdpVersion.TryGetRuntimeVersion,
            sp.GetRequiredService<ILogger<LinuxFreeRdpVersionCheck>>()));

        // MCP bridge (pipe server for polyterm-mcp.exe). The pipe name is the current user's own (McpPipe)
        // unless POLYTERM_MCP_PIPE_NAME or POLYTERM_PIPE overrides it. PolyTerm.FlaUI.Tests uses the former
        // so a test-launched instance never risks colliding with (or a test client connecting to) an
        // already-running real PolyTerm.exe on the same pipe name.
        services.AddSingleton<IApprovalGate, ApprovalGateService>();
        services.AddSingleton<McpConnectionReporter>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<McpBridgeService>(sp, McpPipe.ResolveForApp()));

        // Detected USB COM ports, surfaced as quick-connect entries at the bottom of the connection
        // tree (issue #33). Same explicit Start()/Stop() lifecycle convention as McpBridgeService above.
        services.AddSingleton<ComPortWatcherService>();
        services.AddSingleton<IComPortWatcher>(sp => sp.GetRequiredService<ComPortWatcherService>());

        // The status bar's vault item (issue #487). Which vault this run uses is fixed here, at start-up, like the
        // providers registered above; a change in settings shows as a pending restart.
        var activeVault = VaultRegistry.FindOffered(App.Settings.VaultProvider);
        services.AddSingleton(sp => new VaultStatusMonitor(
            activeVault?.Activate(sp, App.Settings),
            () => VaultRegistry.FindOffered(App.Settings.VaultProvider)?.Id ?? VaultRegistry.NoneId,
            () => DateTimeOffset.Now,
            action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            sp.GetRequiredService<ILogger<VaultStatusMonitor>>()));

        // The status bar's keyring item (issue #489): only Linux's keyring has problems worth showing.
        services.AddSingleton(sp => new KeyringStatusMonitor(
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? new LinuxKeyring() : null,
            () => DateTimeOffset.Now,
            action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            sp.GetRequiredService<ILogger<KeyringStatusMonitor>>()));

        // Checking for a newer version (issue #685).
        services.AddSingleton(sp => new UpdateChecker(
            App.Settings, App.Settings.Save, ReleaseVersion.Running, LatestRelease.RunningPlatform,
            UpdateChecker.CanCheckAutomatically(
                developmentBuild: AppLogLevel.BuildDefault == LogLevel.Debug,
                Environment.GetEnvironmentVariable("POLYTERM_DATA_DIR"),
                Environment.GetEnvironmentVariable(UpdateChecker.NoCheckVariable)),
            PackageInstall.Detect(
                AppContext.BaseDirectory,
                Environment.GetEnvironmentVariable("FLATPAK_ID"),
                Environment.GetEnvironmentVariable("SNAP")),
            () => DateTimeOffset.UtcNow,
            sp.GetRequiredService<ILogger<UpdateChecker>>()));

        if (OperatingSystem.IsWindows())
        {
            var everyoneFolder = WindowsUpdateInstaller.ReadMsiFolder(Microsoft.Win32.RegistryHive.LocalMachine);
            var userFolder = WindowsUpdateInstaller.ReadMsiFolder(Microsoft.Win32.RegistryHive.CurrentUser);
            services.AddSingleton<IUpdateInstaller>(new WindowsUpdateInstaller(AppContext.BaseDirectory, everyoneFolder, userFolder));
            if (EveryoneCopy.For(AppContext.BaseDirectory, everyoneFolder, userFolder) is { } copy)
                services.AddSingleton<IEveryoneCopy>(copy);
        }
        else if (OperatingSystem.IsMacOS())
            services.AddSingleton<IUpdateInstaller>(new MacUpdateInstaller(AppContext.BaseDirectory));
        else if (OperatingSystem.IsLinux())
            services.AddSingleton<IUpdateInstaller>(new LinuxUpdateInstaller(AppContext.BaseDirectory));

        // Installing one (issue #690). A development build has none of a release's files to replace.
        services.AddSingleton(sp => new Updater(
            AppLogLevel.BuildDefault == LogLevel.Debug ? null : sp.GetService<IUpdateInstaller>(),
            ReleaseVersion.Running, LatestRelease.RunningPlatform, SignedChecksums.TrustedKeys,
            sp.GetRequiredService<ILogger<Updater>>()));

        // ViewModels
        services.AddSingleton(new TabGroupStore(App.Settings, App.Settings.Save));
        services.AddTransient<MainViewModel>();
        services.AddTransient<ConnectionTreeViewModel>();

        var provider = services.BuildServiceProvider();
        // Says which build and process wrote this log file.
        provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppCompositionRoot))
            .LogInformation("PolyTerm {Version} starting on {OperatingSystem} ({Architecture}), PID {ProcessId}, log level {Level}.",
                typeof(AppCompositionRoot).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture, Environment.ProcessId, logLevel);
        if (logLevelInvalid)
        {
            provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppCompositionRoot))
                .LogWarning("Ignoring {Variable}={Value}: not a log level name (Trace, Debug, Information, Warning, Error, Critical, None). Using {Level}.",
                    AppLogLevel.EnvironmentVariable, logLevelOverride, logLevel);
        }

        if (vncKeystrokesOptedIn)
        {
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppCompositionRoot));
            if (AppLogFilters.IncludesVncKeystrokes(logLevel, vncKeystrokesOptedIn))
            {
                logger.LogWarning("{Variable} is set: everything typed into a VNC session, including passwords, is written to this log and saved in the log file. Don't share either without checking it.",
                    AppLogFilters.VncKeystrokesVariable);
            }
            else
            {
                logger.LogWarning("Ignoring {Variable}: it only works with {LevelVariable}=Trace.",
                    AppLogFilters.VncKeystrokesVariable, AppLogLevel.EnvironmentVariable);
            }
        }

        return provider;
    }
}
