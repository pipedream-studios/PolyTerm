namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Reads the version of the FreeRDP library loaded at runtime by the native RDP shim (issue #811).
/// On Linux, PolyTerm links the distribution's FreeRDP rather than bundling its own, so older
/// distributions can ship a version missing important security fixes.
/// </summary>
public static class FreeRdpVersion
{
    private static Version? s_cachedVersion;

    /// <summary>
    /// Lowest FreeRDP version PolyTerm considers current on Linux. Older versions trigger a
    /// dismissible warning before connecting.
    /// </summary>
    public static Version MinimumRecommended { get; } = new(3, 33, 1);

    /// <summary>
    /// Returns the runtime version of the loaded FreeRDP library, or <c>null</c> if the native shim
    /// cannot be loaded or does not report a valid version.
    /// </summary>
    public static Version? TryGetRuntimeVersion()
    {
        if (s_cachedVersion is { } cached)
            return cached;

        if (!NativeMethods.TryLoadLibrary())
            return null;

        try
        {
            NativeMethods.prdp_freerdp_version(out var major, out var minor, out var revision);
            if (major < 0 || minor < 0 || revision < 0)
                return null;

            var version = new Version(major, minor, revision);
            s_cachedVersion = version;
            return version;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="version"/> is older than <see cref="MinimumRecommended"/>.</summary>
    public static bool IsOlderThanRecommended(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var normalized = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        return normalized < MinimumRecommended;
    }
}
