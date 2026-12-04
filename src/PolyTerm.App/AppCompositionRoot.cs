using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Serial;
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
        services.AddSingleton<IHostKeyChangePrompt, HostKeyChangePromptService>();
        services.AddPolyTermEngine(new EngineOptions
        {
            DatabasePath = Path.Combine(AppPaths.ConfigDirectory, "PolyTerm.db"),
            // Both providers previously had no config path at all in the shipped app (issue #73) —
            // App.Settings.VaultProvider is the on-switch; leaving it "None" (the default) keeps
            // today's behavior exactly (only the OS keychain provider registered).
            KeePass = App.Settings.VaultProvider == "KeePass"
                ? new KeePassProviderOptions { KeePassRpcPort = App.Settings.KeePassRpcPort }
                : null,
            Bitwarden = App.Settings.VaultProvider == "Bitwarden"
                ? new BitwardenProviderOptions { BaseUrl = App.Settings.BitwardenBaseUrl, DeviceIdentifier = App.Settings.BitwardenDeviceId }
                : null,
        });
        services.AddPolyTermSsh();
        services.AddPolyTermLocalShell();
        services.AddPolyTermRdpFreerdp();
        services.AddPolyTermWeb();
        services.AddPolyTermTelnet();
        services.AddPolyTermSerial();
        services.AddPolyTermVnc();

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

        // The status bar's vault item (issue #487). Which provider and port this run uses is fixed here, at
        // start-up, like the providers registered above; a change in settings shows as a pending restart.
        var activeVault = App.Settings.VaultProvider;
        var keePassPort = App.Settings.KeePassRpcPort;
        services.AddSingleton(sp => new VaultStatusMonitor(
            activeVault,
            () => App.Settings.VaultProvider,
            sp.GetService<BitwardenApiClient>(),
            ct => sp.GetRequiredService<KeePassStatusChecker>().CheckAsync(keePassPort, ct),
            keePassPort,
            () => DateTimeOffset.Now,
            action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            sp.GetRequiredService<ILogger<VaultStatusMonitor>>()));

        // The status bar's keyring item (issue #489): only Linux's keyring has problems worth showing.
        services.AddSingleton(sp => new KeyringStatusMonitor(
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? new LinuxKeyring() : null,
            () => DateTimeOffset.Now,
            action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            sp.GetRequiredService<ILogger<KeyringStatusMonitor>>()));

        // ViewModels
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
