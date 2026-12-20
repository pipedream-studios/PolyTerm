using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PolyTerm.App.Vault.KeePassXc;

/// <summary>
/// Windows keeps a window behind the app that has the focus unless that app allows it forward, so KeePassXC's unlock
/// window stayed behind PolyTerm with only its taskbar button flashing (issue #656).
/// </summary>
internal static class KeePassXcForeground
{
    /// <summary>Lets KeePassXC bring its windows forward. Call while PolyTerm has the focus.</summary>
    public static void Allow()
    {
        if (!OperatingSystem.IsWindows()) return;

        foreach (var process in Process.GetProcessesByName("KeePassXC"))
        {
            using (process) AllowSetForegroundWindow(process.Id);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
