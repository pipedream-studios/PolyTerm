using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace PolyTerm.App.Views;

/// <summary>
/// Whether the user has turned animations off in the system's settings (issue #872): Reduce motion on macOS,
/// Animation effects on Windows, and Reduce Animation (GNOME) or reduced motion on Linux, through the desktop portal.
/// Avalonia 12.2.2 has nothing for this.
/// </summary>
internal static partial class SystemAnimations
{
    private static LinuxPortal? s_portal;

    /// <summary>
    /// Whether they are off now. Quick enough to ask often: macOS and Windows are asked each time, and on Linux the
    /// first call starts listening to the portal. False while it isn't known. UI thread only.
    /// </summary>
    public static bool AreOff()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var on, 0) && on == 0;
            if (OperatingSystem.IsMacOS())
                return SendForBool(Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace")),
                    sel_registerName("accessibilityDisplayShouldReduceMotion"));
            if (OperatingSystem.IsLinux())
                return (s_portal ??= new LinuxPortal()).AnimationsOff;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not worth more than an icon that turns.
        }
        return false;
    }

    /// <summary>
    /// What a setting from the portal says: true if animations are off, false if not, null if it is another setting.
    /// </summary>
    internal static bool? SaysOff(string area, string key, VariantValue value)
    {
        while (value.Type == VariantValueType.Variant) value = value.GetVariantValue(); // Read wraps it once more
        return (area, key, value.Type) switch
        {
            (LinuxPortal.Gnome, LinuxPortal.GnomeKey, VariantValueType.Bool)     => !value.GetBool(),
            (LinuxPortal.Shared, LinuxPortal.SharedKey, VariantValueType.UInt32) => value.GetUInt32() == 1,
            _ => null,
        };
    }

    /// <summary>Reads both settings once and follows their changes, for as long as PolyTerm runs.</summary>
    private sealed class LinuxPortal
    {
        public const string Gnome = "org.gnome.desktop.interface";
        public const string GnomeKey = "enable-animations";
        public const string Shared = "org.freedesktop.appearance";
        public const string SharedKey = "reduced-motion";

        private const string Portal = "org.freedesktop.portal.Desktop";
        private const string PortalPath = "/org/freedesktop/portal/desktop";
        private const string Settings = "org.freedesktop.portal.Settings";

        private volatile bool _gnomeOff;
        private volatile bool _sharedOff;

        public LinuxPortal() => _ = Task.Run(FollowAsync);

        public bool AnimationsOff => _gnomeOff || _sharedOff;

        private async Task FollowAsync()
        {
            try
            {
                if (DBusAddress.Session is not { Length: > 0 } address) return;
                var connection = new DBusConnection(address); // kept open for the changes
                await connection.ConnectAsync().ConfigureAwait(false);
                // First the changes, then the values, so that none is missed in between.
                await connection.WatchSignalAsync(Portal, PortalPath, Settings, "SettingChanged",
                    static (m, _) =>
                    {
                        var reader = m.GetBodyReader();
                        return (Area: reader.ReadString(), Key: reader.ReadString(), Value: reader.ReadVariantValue());
                    },
                    change => { if (change.HasValue) Take(change.Value.Area, change.Value.Key, change.Value.Value); },
                    ObserverFlags.None, emitOnCapturedContext: false).ConfigureAwait(false);
                await ReadAsync(connection, Gnome, GnomeKey).ConfigureAwait(false);
                await ReadAsync(connection, Shared, SharedKey).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // No session bus or no portal: the icon turns.
            }
        }

        private async Task ReadAsync(DBusConnection connection, string area, string key)
        {
            try
            {
                Take(area, key, await connection.CallMethodAsync(Message(), static (m, _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false));
            }
            catch (DBusErrorReplyException)
            {
                // This desktop doesn't have the setting.
            }

            MessageBuffer Message()
            {
                using var writer = connection.GetMessageWriter();
                // Not ReadOne, which older portals don't have.
                writer.WriteMethodCallHeader(Portal, PortalPath, Settings, "Read", "ss", MessageFlags.None);
                writer.WriteString(area);
                writer.WriteString(key);
                return writer.CreateMessage();
            }
        }

        private void Take(string area, string key, VariantValue value)
        {
            if (SaysOff(area, key, value) is not { } off) return;
            if (area == Gnome) _gnomeOff = off;
            else _sharedOff = off;
        }
    }

    private const uint SpiGetClientAreaAnimation = 0x1042;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, out int value, uint update);

    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool SendForBool(nint receiver, nint selector);
}
