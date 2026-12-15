using System.Text.Json;
using System.Text.Json.Serialization;

namespace PolyTerm.App;

/// <summary>User-level app settings, persisted as JSON in a per-OS app-data directory.</summary>
internal sealed class AppSettings : IJsonOnDeserialized
{
    /// <summary>The ID of the theme in use (View → Theme). An ID no theme has falls back to the default one.</summary>
    [JsonPropertyName("theme")]
    public string ThemeId { get; set; } = Themes.BuiltInThemes.DefaultId;

    /// <summary>
    /// Which variant of the theme to show: "Light", "Dark", or "Default" (follow the system), which a new
    /// install gets. Kept, but without effect, while the theme has only one variant. A file that has been
    /// saved before has this written in it, so it keeps what it had.
    /// </summary>
    [JsonPropertyName("themeVariant")]
    public string ThemeVariant { get; set; } = "Default";

    /// <summary>
    /// The user's own UI font family (View → Theme → Interface Font…, issue #528), which wins over the theme's.
    /// Null means "Match theme". A family that isn't installed is ignored, so the theme's font is used.
    /// </summary>
    [JsonPropertyName("interfaceFontFamily")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InterfaceFontFamily { get; set; }

    /// <summary>The user's own UI font size, from 11 to 16 (issue #528), which wins over the theme's. Null means "Match theme".</summary>
    [JsonPropertyName("interfaceFontSize")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InterfaceFontSize { get; set; }

    /// <summary>
    /// Saved toolbar layouts by toolbar name (<c>"main"</c>), each a list of action IDs plus <c>"separator"</c> and
    /// <c>"spacer"</c> (issue #453). A toolbar with no entry has its built-in layout. Kept as raw JSON so an entry
    /// this build can't read, or a toolbar a newer build has, is written back as it was. Read and change it
    /// through <see cref="Actions.ToolbarLayoutStore"/>.
    /// </summary>
    [JsonPropertyName("toolbars")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Toolbars { get; set; }

    /// <summary>
    /// Default MCP approval policy for state-changing tools (connection_open, terminal_execute,
    /// terminal_send_keys, sftp_write/delete/rename): "Prompt", "Allow", or "Deny". Individual
    /// connections can override this via their own "mcpPolicy" setting. Defaults to "Prompt" —
    /// nothing is silently auto-approved until explicitly configured otherwise.
    /// </summary>
    /// <summary>
    /// Terminal font family name - a bundled family (<c>TerminalFonts.Bundled</c>) or an installed one. Null
    /// means the per-OS default (<c>TerminalFonts.PlatformDefault</c>), resolved at runtime rather than
    /// stored, so a settings file moved between machines doesn't pin one OS's font on another.
    /// </summary>
    [JsonPropertyName("terminalFontFamily")]
    public string? TerminalFontFamily { get; set; }

    /// <summary>Terminal font size in device-independent pixels. Ctrl+wheel still zooms an individual tab.</summary>
    [JsonPropertyName("terminalFontSize")]
    public double TerminalFontSize { get; set; } = 14;

    /// <summary>Terminal colour scheme name (<c>TerminalColorScheme.BuiltIn</c>); null means none chosen, so a terminal takes the theme's suggestion, else the default scheme. A connection's own "colorScheme" setting overrides it.</summary>
    [JsonPropertyName("terminalColorScheme")]
    public string? TerminalColorScheme { get; set; }

    /// <summary>Terminal cursor shape: "Underline", "Bar" or "Block".</summary>
    [JsonPropertyName("terminalCursorStyle")]
    public string TerminalCursorStyle { get; set; } = "Underline";

    /// <summary>
    /// Copy a terminal selection to the clipboard as soon as the mouse drag that made it ends (View → Copy on
    /// Select). App-wide only, with no per-connection override: behaviour that differed from tab to tab would
    /// have people pasting stale clipboard contents without noticing (issue #346).
    /// </summary>
    [JsonPropertyName("terminalCopyOnSelect")]
    public bool TerminalCopyOnSelect { get; set; }

    /// <summary>
    /// Keep a terminal tab open when its session ends on its own (the remote shell exits, the connection drops, a
    /// serial adapter is unplugged), with its output and the reason it ended, and Reconnect and Close buttons
    /// (View → Keep Ended Sessions Open, issue #351). Off by default, so the tab closes as it always has. A tab the
    /// user closes always goes. App-wide only.
    /// </summary>
    [JsonPropertyName("keepEndedTabsOpen")]
    public bool KeepEndedTabsOpen { get; set; }

    [JsonPropertyName("mcpApprovalPolicy")]
    public string McpApprovalPolicy { get; set; } = "Prompt";

    /// <summary>
    /// Per-connection MCP call rate limit (spec §4.7 design rule 4: "a local policy knob, not a
    /// monetization lever" — generous by default, no artificial daily cap). Each pipe connection
    /// gets its own budget; one busy MCP client can't starve another's. 0 or less disables the limit.
    /// </summary>
    [JsonPropertyName("mcpMaxCallsPerMinute")]
    public int McpMaxCallsPerMinute { get; set; } = 120;

    /// <summary>
    /// Which external credential vault provider to enable, if any: "None" (default — only the OS
    /// keychain is available), "KeePass", or "Bitwarden". Both providers exist and work in
    /// <c>PolyTerm.Engine</c> (see <c>KeePassProvider</c>/<c>BitwardenProvider</c>) but were
    /// previously unreachable from the shipped app at all — <see cref="AppCompositionRoot"/> never
    /// set <c>EngineOptions.KeePass</c>/<c>.Bitwarden</c>, so there was no config path, GUI or
    /// otherwise, to turn either on (issue #73).
    /// </summary>
    [JsonPropertyName("vaultProvider")]
    public string VaultProvider { get; set; } = "None";

    /// <summary>Local TCP port KeePassRPC's WebSocket endpoint listens on: its default, 12546, unless KeePassRPC was set up otherwise. Only used when <see cref="VaultProvider"/> is "KeePass".</summary>
    [JsonPropertyName("keePassRpcPort")]
    public int KeePassRpcPort { get; set; } = DefaultKeePassRpcPort;

    /// <summary>KeePassRPC's default port.</summary>
    internal const int DefaultKeePassRpcPort = 12546;

    /// <summary>
    /// What this setting defaulted to until issue #495: KeePassHttp's port, an older plugin PolyTerm doesn't speak.
    /// Settings are saved whole, so most saved files hold it without anyone having chosen it.
    /// </summary>
    internal const int OldDefaultKeePassRpcPort = 19455;

    /// <summary>Reads a saved <see cref="OldDefaultKeePassRpcPort"/> as KeePassRPC's own (issue #495). Only on load: a port typed in Vault Provider is kept.</summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (KeePassRpcPort == OldDefaultKeePassRpcPort) KeePassRpcPort = DefaultKeePassRpcPort;
    }

    /// <summary>
    /// Base URL of the Bitwarden/Vaultwarden vault server itself — talked to directly via its own
    /// API, no CLI or local daemon involved (issue #78). Only used when <see cref="VaultProvider"/>
    /// is "Bitwarden".
    /// </summary>
    [JsonPropertyName("bitwardenBaseUrl")]
    public string BitwardenBaseUrl { get; set; } = "https://vault.bitwarden.com";

    /// <summary>
    /// A stable per-installation device identifier sent on every Bitwarden login, generated once and
    /// reused thereafter, so the server doesn't treat every PolyTerm launch as a brand-new device.
    /// </summary>
    [JsonPropertyName("bitwardenDeviceId")]
    public string BitwardenDeviceId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Account email from the most recent successful Bitwarden login, remembered unconditionally
    /// (not a secret) so <see cref="Views.BitwardenLoginDialog"/> can pre-fill it on the next launch
    /// instead of asking for both email and master password every time. Also used to look up a
    /// "Remember this device" OS-keychain entry, if one exists, for a fully silent auto-unlock.
    /// </summary>
    [JsonPropertyName("bitwardenLastEmail")]
    public string? BitwardenLastEmail { get; set; }

    private static string SettingsPath => Path.Combine(AppPaths.ConfigDirectory, "settings.json");

    /// <summary>Loads settings from disk, falling back to defaults if the file is missing or invalid.</summary>
    public static AppSettings Load()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) return new AppSettings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>Persists settings to disk. Failures are swallowed — settings are best-effort.</summary>
    public void Save()
    {
        try { File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this)); }
        catch { }
    }
}
