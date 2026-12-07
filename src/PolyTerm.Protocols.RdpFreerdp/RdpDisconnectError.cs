using System.Globalization;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Details of a post-connect RDP disconnect reported by the native shim (issue #380).
/// </summary>
internal sealed class RdpDisconnectedEventArgs(string? message, uint errorCode, bool hadDesktopFrame) : EventArgs
{
    public string? Message { get; } = message;
    public uint ErrorCode { get; } = errorCode;

    /// <summary>
    /// True if the server ever drew a non-black pixel before disconnecting. FreeRDP's initial GDI canvas
    /// and a dead xrdp session that exits before starting its window manager are both all black.
    /// </summary>
    public bool HadDesktopFrame { get; } = hadDesktopFrame;
}

/// <summary>
/// Classifies a post-connect RDP disconnect reported by FreeRDP and turns unexpected ones into a
/// user-facing exception (issue #380).
/// </summary>
internal static class RdpDisconnectError
{
    // FreeRDP's error class 1 (ERRINFO_*) from freerdp/error.h.
    internal const uint RpcInitiatedDisconnectByUser = 0x0001000B;
    internal const uint LogoffByUser = 0x0001000C;

    /// <summary>
    /// True when the server ended a session that had already shown a desktop, with no error or a normal
    /// user logoff/disconnect code — the RDP equivalent of typing <c>exit</c> in a shell. When no desktop
    /// pixels ever arrived, even <c>ERRINFO_LOGOFF_BY_USER</c> is treated as a fault: a user cannot sign
    /// out of a desktop they never saw (for example xrdp ending a session whose window manager exited
    /// immediately after login).
    /// </summary>
    public static bool IsCleanClose(uint errorCode, bool hadDesktopFrame) =>
        hadDesktopFrame && errorCode is 0 or RpcInitiatedDisconnectByUser or LogoffByUser;

    /// <summary>Builds the user-facing exception for a post-connect disconnect that faulted the session.</summary>
    public static Exception ToException(string? message, uint errorCode, bool hadDesktopFrame)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? errorCode != 0 ? $"FreeRDP error 0x{errorCode.ToString("X8", CultureInfo.InvariantCulture)}." : null
            : message;

        var text = !hadDesktopFrame
            ? detail is not null
                ? $"The server ended the RDP session before showing a desktop: {detail}"
                : "The server ended the RDP session before showing a desktop."
            : detail is not null
                ? $"The RDP session ended unexpectedly: {detail}"
                : "The RDP session ended unexpectedly.";

        return new InvalidOperationException(text);
    }
}
