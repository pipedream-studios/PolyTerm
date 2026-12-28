using Microsoft.Extensions.Logging;
using PolyTerm.Protocols.RdpFreerdp;

namespace PolyTerm.App;

/// <summary>
/// Checks whether the system's FreeRDP on Linux is older than <see cref="FreeRdpVersion.MinimumRecommended"/>
/// (issue #811). Only Linux uses the distribution's FreeRDP; Windows and macOS bundle their own.
/// </summary>
internal sealed class LinuxFreeRdpVersionCheck(
    AppSettings settings,
    Action saveSettings,
    bool isLinux,
    Func<Version?> getVersion,
    ILogger<LinuxFreeRdpVersionCheck> logger)
{
    /// <summary>The lowest FreeRDP version PolyTerm considers current on Linux.</summary>
    public static Version MinimumRecommended => FreeRdpVersion.MinimumRecommended;

    /// <summary>
    /// Returns the loaded FreeRDP version when this is Linux and it is older than
    /// <see cref="MinimumRecommended"/>; otherwise <c>null</c>.
    /// </summary>
    public Version? GetOldVersion()
    {
        if (!isLinux)
            return null;

        var version = getVersion();
        return version is not null && FreeRdpVersion.IsOlderThanRecommended(version)
            ? version
            : null;
    }

    /// <summary>
    /// Returns the loaded FreeRDP version if a pre-connect warning dialog should be shown for
    /// <paramref name="protocolId"/> (Linux, RDP, older than <see cref="MinimumRecommended"/>, and
    /// not dismissed for good); otherwise <c>null</c>.
    /// </summary>
    public Version? GetVersionRequiringWarning(string? protocolId) =>
        string.Equals(protocolId, "rdp", StringComparison.OrdinalIgnoreCase) && !settings.DismissedOldFreeRdpWarning
            ? GetOldVersion()
            : null;

    /// <summary>Records that the user dismissed the warning for good.</summary>
    public void DismissForGood()
    {
        if (settings.DismissedOldFreeRdpWarning)
            return;

        settings.DismissedOldFreeRdpWarning = true;
        saveSettings();
    }

    /// <summary>
    /// Logs a warning when an MCP <c>connection_open</c> opens an RDP session on Linux with an old
    /// system FreeRDP (MCP opens sessions without showing the GUI warning dialog).
    /// </summary>
    public void LogIfOldForMcp(string? protocolId, string connectionName)
    {
        if (!string.Equals(protocolId, "rdp", StringComparison.OrdinalIgnoreCase))
            return;

        if (GetOldVersion() is { } version)
        {
            logger.LogWarning(
                "Opening RDP connection {Connection} via MCP with system FreeRDP {Version} (older than {Minimum}); "
                + "update FreeRDP through your distribution for security fixes (on Debian 13, use trixie-backports).",
                connectionName, version, MinimumRecommended);
        }
    }
}
