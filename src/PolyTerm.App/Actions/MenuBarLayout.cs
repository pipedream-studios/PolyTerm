namespace PolyTerm.App.Actions;

/// <summary>One item in a menu bar definition (<see cref="MenuBarLayout"/>, issue #529).</summary>
public abstract record MenuEntry;

/// <summary>A separator line between groups of menu items.</summary>
public sealed record MenuSeparatorEntry : MenuEntry
{
    public static MenuSeparatorEntry Instance { get; } = new();
}

/// <summary>
/// A menu item backed by a <see cref="UiAction"/> in <see cref="ActionRegistry"/>. Its enabled state, tooltip,
/// shortcut and command come from the action.
/// </summary>
/// <param name="ActionId">The action's stable ID.</param>
/// <param name="Header">Optional header override (with <c>_</c> access key) when a menu placement uses wording different from <see cref="UiAction.MenuText"/>.</param>
/// <param name="AlwaysVisible">True to keep the item visible in the menu even when the toolbar hides the action (for example Start/Stop Recording).</param>
/// <param name="Checkable">True to draw the item as a check box bound to <see cref="UiAction.IsChecked"/>.</param>
public sealed record MenuActionEntry(string ActionId, string? Header = null, bool AlwaysVisible = false, bool Checkable = false) : MenuEntry;

/// <summary>A menu-only item that runs a host-supplied callback with an optional parameter (used until parameterised actions arrive in issue #530).</summary>
public sealed record MenuCustomEntry(string Header, string Key, string? Parameter = null) : MenuEntry;

/// <summary>A menu-only submenu whose children are populated dynamically by the host (for example View → Theme).</summary>
public sealed record MenuSlotEntry(string Header, string SlotId) : MenuEntry;

/// <summary>A submenu (top-level or nested) with a fixed list of child entries.</summary>
public sealed record MenuSubmenuEntry(string Header, IReadOnlyList<MenuEntry> Items) : MenuEntry;

/// <summary>
/// Declarative structure of the main window's menu bar (issue #529). Registry-backed items reference actions by
/// their stable IDs; dynamic or parameterised submenus use <see cref="MenuSlotEntry"/> and <see cref="MenuCustomEntry"/>.
/// </summary>
public static class MenuBarLayout
{
    /// <summary>Slot ID for View → Theme, filled dynamically by <c>ThemeMenu</c>.</summary>
    public const string ThemeSlot = "theme";

    /// <summary>Custom entry key for File → New Connection → &lt;protocol&gt; (parameter is the protocol ID).</summary>
    public const string NewConnectionProtocol = "connection.new.protocol";

    private static readonly MenuSeparatorEntry Sep = MenuSeparatorEntry.Instance;

    /// <summary>The built-in main menu bar.</summary>
    public static IReadOnlyList<MenuSubmenuEntry> Default { get; } =
    [
        new("_File",
        [
            new MenuActionEntry("action.connection.quick"),
            Sep,
            new MenuSubmenuEntry("_New Connection",
            [
                new MenuCustomEntry("_SSH…", NewConnectionProtocol, "ssh"),
                new MenuActionEntry("action.shell.new", Header: "_Local Shell"),
                Sep,
                new MenuCustomEntry("_RDP…", NewConnectionProtocol, "rdp"),
                new MenuCustomEntry("_VNC…", NewConnectionProtocol, "vnc"),
                new MenuCustomEntry("Se_rial…", NewConnectionProtocol, "serial"),
                new MenuCustomEntry("_Telnet…", NewConnectionProtocol, "telnet"),
                new MenuCustomEntry("Rlo_gin…", NewConnectionProtocol, "rlogin"),
                new MenuCustomEntry("Ra_w TCP…", NewConnectionProtocol, "raw"),
                new MenuCustomEntry("_HTTP…", NewConnectionProtocol, "http"),
                new MenuCustomEntry("HTTP_S…", NewConnectionProtocol, "https"),
            ]),
            Sep,
            new MenuSubmenuEntry("_Import",
            [
                new MenuActionEntry("action.import.mremoteng"),
                new MenuActionEntry("action.import.mobaxterm"),
            ]),
            Sep,
            new MenuActionEntry("action.app.exit"),
        ]),
        new("_Session",
        [
            new MenuActionEntry("action.recording.start", AlwaysVisible: true),
            new MenuActionEntry("action.recording.pause"),
            new MenuActionEntry("action.recording.resume"),
            new MenuActionEntry("action.recording.stop", AlwaysVisible: true),
            Sep,
            new MenuActionEntry("action.sftp.toggle"),
            new MenuActionEntry("action.session.ctrlAltDelete"),
            Sep,
            new MenuActionEntry("action.tab.moveLeft"),
            new MenuActionEntry("action.tab.moveRight"),
            Sep,
            new MenuActionEntry("action.session.detached"),
        ]),
        new("_Macros",
        [
            new MenuActionEntry("action.macros.manage"),
        ]),
        new("_MCP",
        [
            new MenuSubmenuEntry("Default Approval Policy",
            [
                new MenuActionEntry("action.mcp.policyPrompt"),
                new MenuActionEntry("action.mcp.policyAllow"),
                new MenuActionEntry("action.mcp.policyDeny"),
            ]),
            new MenuActionEntry("action.mcp.rateLimit"),
            new MenuActionEntry("action.mcp.startApp", Checkable: true),
        ]),
        new("_View",
        [
            new MenuActionEntry("action.palette.open"),
            Sep,
            new MenuActionEntry("action.tree.toggle"),
            new MenuActionEntry("action.sftp.toggle", Header: "_SFTP Sidebar"),
            new MenuActionEntry("action.multiview.toggle", Checkable: true),
            Sep,
            new MenuSlotEntry("_Theme", ThemeSlot),
            new MenuActionEntry("action.terminal.appearance"),
            new MenuActionEntry("action.toolbar.customise"),
            new MenuActionEntry("action.sftp.customiseToolbar"),
            new MenuActionEntry("action.terminal.copyOnSelect", Checkable: true),
            new MenuActionEntry("action.session.keepEndedTabs", Checkable: true),
            new MenuActionEntry("action.app.askBeforeQuitting", Checkable: true),
            new MenuActionEntry("action.vault.settings"),
            new MenuActionEntry("action.vault.bitwardenLogin"),
        ]),
        new("_Help",
        [
            new MenuActionEntry("action.help.logFolder"),
            Sep,
            new MenuActionEntry("action.help.checkForUpdates"),
            new MenuActionEntry("action.help.automaticUpdateChecks", Checkable: true),
            new MenuActionEntry("action.help.removeEveryoneCopy"),
            Sep,
            new MenuActionEntry("action.help.about"),
        ]),
    ];
}
