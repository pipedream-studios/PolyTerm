using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.Themes;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// Picks the surface control for a <see cref="SessionTabViewModel"/> based on its
/// <see cref="SessionTabViewModel.Surface"/> kind — <see cref="TerminalSurface"/> for
/// <see cref="SurfaceKind.Terminal"/>, <see cref="FramebufferSurface"/> for
/// <see cref="SurfaceKind.Framebuffer"/> (VNC and RDP both use this), <see cref="WebSurface"/>
/// for <see cref="SurfaceKind.WebView"/>.
/// Used as <c>TabControl.ContentTemplate</c>'s inner surface template so new surface kinds only mean
/// adding one more arm here, not touching the tab's outer layout (SFTP panel, splitter, etc.).
/// </summary>
public sealed class SessionSurfaceTemplateSelector : IDataTemplate
{
    public bool Match(object? data) => data is SessionTabViewModel;

    public Control Build(object? param)
    {
        if (param is SessionTabViewModel { Surface: SurfaceKind.Framebuffer })
            return BuildFramebufferSurface();

        if (param is SessionTabViewModel { Surface: SurfaceKind.WebView })
            return BuildWebSurface();

        var surface = new TerminalSurface
        {
            [!TerminalSurface.ChannelProperty] = new Binding(nameof(SessionTabViewModel.DisplayTerminal)),
            // Once the session has ended its tab can stay on show (issue #351): the surface then sends nothing.
            [!TerminalSurface.IsReadOnlyProperty] = new Binding(nameof(SessionTabViewModel.IsEnded)),
            [!TerminalSurface.EmulatorTitleProperty] = new Binding(nameof(SessionTabViewModel.OscTitle))
            {
                Mode = BindingMode.OneWayToSource,
            },
        };
        AutomationProperties.SetAutomationId(surface, "TerminalSurface");
        AutomationProperties.SetAccessibilityView(surface, AccessibilityView.Content);

        // Follow the saved terminal appearance, live. Subscribed only while in the visual tree so a closed tab's
        // surface isn't kept alive by App's static event. On re-attach (switching back to the tab) it's only
        // re-applied if the setting changed while detached, so a tab's own Ctrl+wheel zoom survives.
        var profile = (param as SessionTabViewModel)?.Profile;
        var appliedVersion = -1;
        void Apply()
        {
            if (appliedVersion == App.TerminalAppearanceVersion) return;
            appliedVersion = App.TerminalAppearanceVersion;
            ApplyTerminalAppearance(surface, profile);
        }
        void OnChanged(object? s, EventArgs e) => Apply();
        void ApplyCopyOnSelect() => surface.CopyOnSelect = App.Settings.TerminalCopyOnSelect;
        void OnCopyOnSelectChanged(object? s, EventArgs e) => ApplyCopyOnSelect();
        // Only the scheme, so that a tab's own zoom survives a scheme being installed (issue #674).
        void ApplyScheme() => surface.ColorScheme = ResolveColorScheme(profile, App.Settings.TerminalColorScheme, App.Themes?.SuggestedTerminalScheme);
        void OnSchemesChanged(object? s, EventArgs e) => ApplyScheme();
        Apply();
        ApplyCopyOnSelect();
        surface.AttachedToVisualTree   += (_, _) =>
        {
            Apply();
            ApplyScheme(); // the list may have changed while this tab was detached
            ApplyCopyOnSelect();
            App.TerminalAppearanceChanged   += OnChanged;
            App.TerminalSchemesChanged      += OnSchemesChanged;
            App.TerminalCopyOnSelectChanged += OnCopyOnSelectChanged;
        };
        surface.DetachedFromVisualTree += (_, _) =>
        {
            App.TerminalAppearanceChanged   -= OnChanged;
            App.TerminalSchemesChanged      -= OnSchemesChanged;
            App.TerminalCopyOnSelectChanged -= OnCopyOnSelectChanged;
        };
        return surface;
    }

    private static void ApplyTerminalAppearance(TerminalSurface surface, ConnectionProfile? profile)
    {
        surface.TerminalFont = TerminalFonts.Resolve(App.Settings.TerminalFontFamily);
        surface.FontSize     = App.Settings.TerminalFontSize;
        surface.ColorScheme  = ResolveColorScheme(profile, App.Settings.TerminalColorScheme, App.Themes?.SuggestedTerminalScheme);
        surface.CursorStyle  = Enum.TryParse<TerminalCursorStyle>(App.Settings.TerminalCursorStyle, ignoreCase: true, out var style)
            ? style
            : TerminalCursorStyle.Underline;
    }

    /// <summary>
    /// The scheme a terminal shows: the connection's own "colorScheme" setting if it has one, otherwise the
    /// app-wide one, otherwise the theme's suggestion (issue #456). A chosen name that isn't a scheme, built in or
    /// installed (issue #673), such as one that was uninstalled, shows the default scheme, as an uninstalled theme
    /// does; the setting itself is kept, so the scheme is used again once it is installed.
    /// </summary>
    /// <param name="schemes">The schemes to look names up in; <see cref="App.TerminalSchemes"/> if null.</param>
    internal static TerminalColorScheme ResolveColorScheme(ConnectionProfile? profile, string? appScheme, string? themeScheme = null,
        TerminalSchemes? schemes = null)
    {
        schemes ??= App.TerminalSchemes;
        if (profile is not null
            && profile.Settings.TryGetValue("colorScheme", out var value)
            && value.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()))
            return schemes.Find(value.GetString());

        return schemes.Find(string.IsNullOrWhiteSpace(appScheme) ? themeScheme : appScheme);
    }

    private static Control BuildFramebufferSurface() => new FramebufferSurface
    {
        [!FramebufferSurface.ChannelProperty] = new Binding(nameof(SessionTabViewModel.Framebuffer)),
        [!FramebufferSurface.ClipboardSyncProperty] = new Binding(nameof(SessionTabViewModel.ClipboardSync)),
    };

    private static Control BuildWebSurface() => new WebSurface
    {
        [!WebSurface.ChannelProperty] = new Binding(nameof(SessionTabViewModel.Web)),
        [!WebSurface.PageTitleProperty] = new Binding(nameof(SessionTabViewModel.OscTitle))
        {
            Mode = BindingMode.OneWayToSource,
        },
    };
}
