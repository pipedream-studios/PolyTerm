using System.Text.Json;
using System.Text.Json.Serialization;
using PolyTerm.App.Vault;
using PolyTerm.Engine;

namespace PolyTerm.App;

/// <summary>User-level app settings, persisted as JSON in a per-OS app-data directory.</summary>
internal sealed class AppSettings : IJsonOnDeserialized, IJsonOnSerializing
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

    /// <summary>
    /// Ask before quitting while sessions are open, as quitting ends them all (View → Ask Before Quitting, issue
    /// #701). On by default. An update asks its own question, whatever this says.
    /// </summary>
    [JsonPropertyName("askBeforeQuitting")]
    public bool AskBeforeQuitting { get; set; } = true;

    /// <summary>
    /// The known tab groups, each with its name and colour (issue #724). Raw JSON, so that one this build can't read
    /// is written back as it was. Read and change it through <see cref="ViewModels.TabGroupStore"/>.
    /// </summary>
    [JsonPropertyName("tabGroups")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? TabGroups { get; set; }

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
    /// Whether <c>polyterm-mcp</c> may start PolyTerm when an agent uses a tool and it isn't running (MCP → Start
    /// PolyTerm for Agents, issue #195). Off until chosen. Only <c>polyterm-mcp</c> reads it, from the file.
    /// </summary>
    [JsonPropertyName(McpStartApp.SettingName)]
    public bool StartForAgents { get; set; }

    /// <summary>
    /// Whether PolyTerm may check for a newer version by itself (issue #685). Null until the user has been asked,
    /// and until then it doesn't. Checking when the user asks for it always works.
    /// </summary>
    [JsonPropertyName("checkForUpdates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CheckForUpdates { get; set; }

    /// <summary>The version the user chose not to be told about again. A newer one than that is shown.</summary>
    [JsonPropertyName("skippedUpdateVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>The offer to remove the PolyTerm installed for everyone has been made (issue #717). It's only made once.</summary>
    [JsonPropertyName("offeredToRemoveEveryoneCopy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OfferedToRemoveEveryoneCopy { get; set; }

    /// <summary>The user dismissed the Linux warning about an old system FreeRDP library for good (issue #811).</summary>
    [JsonPropertyName("dismissedOldFreeRdpWarning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DismissedOldFreeRdpWarning { get; set; }

    /// <summary>When a check for updates last got an answer.</summary>
    [JsonPropertyName("lastUpdateCheck")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>
    /// The <see cref="VaultDefinition.Id"/> of the external vault to use, or <see cref="VaultRegistry.NoneId"/>
    /// (default: only the OS keychain). An ID this build doesn't have is kept, and no external vault is used.
    /// </summary>
    [JsonPropertyName("vaultProvider")]
    public string VaultProvider { get; set; } = VaultRegistry.NoneId;

    /// <summary>
    /// Each vault's settings under its ID (issue #644). Kept as raw JSON so a vault or value this build doesn't
    /// know is written back as it was. Read and change it through <see cref="Get{T}"/> and <see cref="Set{T}"/>.
    /// </summary>
    [JsonPropertyName("vaults")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<string, JsonElement>?>? Vaults { get; set; }

    /// <summary>
    /// Top-level properties this build has no member for, written back as they were. Holds the vault values where
    /// they lived before issue #644 (<see cref="VaultSetting.LegacyName"/>).
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>A vault's setting, or its default when there's none or it can't be read.</summary>
    public T Get<T>(VaultSetting<T> setting)
    {
        if (Vaults?.GetValueOrDefault(setting.VaultId)?.TryGetValue(setting.Key, out var saved) == true
            && VaultSetting<T>.TryRead(saved, out var value))
            return value;

        var fallback = setting.DefaultValue();
        if (setting.KeepsDefault) Set(setting, fallback);
        return fallback;
    }

    public void Set<T>(VaultSetting<T> setting, T value) =>
        Store(setting, JsonSerializer.SerializeToElement(value));

    private void Store(VaultSetting setting, JsonElement value)
    {
        Vaults ??= [];
        if (Vaults.GetValueOrDefault(setting.VaultId) is not { } values)
            Vaults[setting.VaultId] = values = [];
        values[setting.Key] = value;
    }

    private static IEnumerable<VaultSetting> LegacyVaultSettings =>
        VaultRegistry.All.SelectMany(v => v.Settings).Where(s => s.LegacyName is not null);

    /// <summary>
    /// Brings settings saved before issue #644 into the current shape. A value already under <see cref="Vaults"/>
    /// wins; an older build drops that property when it saves, so what it changed is read from the old places.
    /// </summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        VaultProvider = VaultRegistry.Find(VaultProvider)?.Id ?? VaultProvider;

        foreach (var setting in LegacyVaultSettings)
        {
            if (Vaults?.GetValueOrDefault(setting.VaultId)?.ContainsKey(setting.Key) == true) continue;
            if (Other?.TryGetValue(setting.LegacyName!, out var legacy) == true && setting.ReadLegacy(legacy) is { } value)
                Store(setting, value);
        }
    }

    /// <summary>Copies the vault values back to their old places, which is where an older build looks.</summary>
    void IJsonOnSerializing.OnSerializing()
    {
        foreach (var setting in LegacyVaultSettings)
        {
            if (Vaults?.GetValueOrDefault(setting.VaultId)?.TryGetValue(setting.Key, out var value) == true)
                (Other ??= [])[setting.LegacyName!] = value;
        }
    }

    private static string SettingsPath => Path.Combine(AppPaths.ConfigDirectory, McpStartApp.SettingsFileName);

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
