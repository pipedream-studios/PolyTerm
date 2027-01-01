using System.Management;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.Serial;

/// <summary>
/// Detects USB-attached COM ports via WMI's <c>Win32_PnPEntity</c> class, filtered to the "Ports"
/// PnP class and a <c>PNPDeviceID</c> containing "USB". A motherboard's built-in COM1 has none in its
/// device path (typically <c>ACPI\...</c>). "USB" can be anywhere in it, because some drivers, such as
/// FTDI's, change the start of the path. That's a rule of thumb (issue #33), not a guarantee.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WmiUsbComPortDetector : IComPortDetector
{
    private readonly ILogger<WmiUsbComPortDetector> _logger;

    public WmiUsbComPortDetector(ILogger<WmiUsbComPortDetector> logger) => _logger = logger;

    /// <summary>
    /// Bounds how long a single WMI query is allowed to run. <see cref="ManagementObjectSearcher"/>
    /// has no timeout by default, and this query, usually under a second, has hung for over 15 minutes on a CI
    /// runner. With one, <c>Get()</c>'s enumeration raises a <see cref="ManagementException"/>.
    /// </summary>
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

    public IReadOnlyList<DetectedComPort> GetUsbPorts()
    {
        var results = new List<DetectedComPort>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPClass = 'Ports'")
            {
                Options = new System.Management.EnumerationOptions { Timeout = QueryTimeout },
            };
            using var found = searcher.Get();

            foreach (var obj in found)
            {
                using (obj)
                {
                    var name = obj["Name"] as string;
                    var pnpDeviceId = obj["PNPDeviceID"] as string;
                    if (name is null || pnpDeviceId is null) continue;
                    if (!pnpDeviceId.Contains("USB", StringComparison.OrdinalIgnoreCase)) continue;

                    var match = ComPortNameRegex().Match(name);
                    if (!match.Success) continue;

                    var portName = match.Value[1..^1]; // strip the surrounding "(" ")"
                    results.Add(new DetectedComPort(portName, name));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "USB COM port detection failed; treating as no ports found.");
            return [];
        }
        return results;
    }

    [GeneratedRegex(@"\(COM\d+\)")]
    private static partial Regex ComPortNameRegex();
}
