using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolyTerm.App.Actions;

/// <summary>
/// The toolbar layouts saved in settings (<c>toolbars</c>, issues #453 and #454): which items each toolbar shows,
/// and how it looks. A toolbar with no saved layout has its built-in one, which also gets any action a later build
/// adds. A saved layout is the person's own, so it only changes when they change it. Raises <see cref="Changed"/>
/// on the UI thread when a toolbar is set or reset, so the toolbar can rebuild.
/// </summary>
/// <remarks>
/// A toolbar's entry is a list of items (<c>["action.connection.new", "separator"]</c>), or an object when it also
/// says how the toolbar looks: <c>{"items": [...], "showLabels": false, "iconSize": "large", "spacing": "compact"}</c>.
/// Every key is optional: with no <c>items</c> the toolbar has its built-in layout, and the defaults are labels
/// shown, <c>"normal"</c> icons and <c>"normal"</c> spacing. Keys this build doesn't know are written back as they were.
/// </remarks>
internal sealed class ToolbarLayoutStore(AppSettings settings, Action save)
{
    /// <summary>The name of the main window's toolbar.</summary>
    public const string Main = "main";

    /// <summary>The name of the SFTP browser's toolbar (issue #457).</summary>
    public const string Sftp = "sftp";

    private const string ItemsKey = "items", ShowLabelsKey = "showLabels", IconSizeKey = "iconSize", SpacingKey = "spacing";
    private const string ActionKey = "action", ParamKey = "param", LabelKey = "label";

    /// <summary>A toolbar's saved layout was set or reset. The argument is the toolbar's name.</summary>
    public event EventHandler<string>? Changed;

    /// <summary>Whether this toolbar has a saved list of items. Saved options alone don't count: the built-in items still apply.</summary>
    public bool IsCustomised(string toolbar) => ParseItems(Entry(toolbar)) is not null;

    /// <summary>This toolbar's saved items as plain IDs, or <paramref name="builtIn"/> if it has none.</summary>
    public IReadOnlyList<string> Get(string toolbar, IReadOnlyList<string> builtIn) =>
        ParseItems(Entry(toolbar)) is { } saved ? saved.Select(i => i.Id).ToList() : builtIn;

    /// <summary>This toolbar's saved items (including parameterised ones, issue #530), or <paramref name="builtIn"/> if it has none.</summary>
    public IReadOnlyList<ToolbarItem> GetItems(string toolbar, IReadOnlyList<ToolbarItem> builtIn) =>
        ParseItems(Entry(toolbar)) ?? builtIn;

    /// <summary>Convenience overload taking plain built-in item IDs.</summary>
    public IReadOnlyList<ToolbarItem> GetItems(string toolbar, IReadOnlyList<string> builtIn) =>
        ParseItems(Entry(toolbar)) ?? builtIn.Select(id => new ToolbarItem(id)).ToList();

    /// <summary>How this toolbar looks: what is saved, and the default for whatever isn't (or isn't a value this build knows).</summary>
    public ToolbarOptions GetOptions(string toolbar)
    {
        if (Entry(toolbar) is not { ValueKind: JsonValueKind.Object } entry) return ToolbarOptions.Default;

        var showLabels = !(entry.TryGetProperty(ShowLabelsKey, out var labels) && labels.ValueKind == JsonValueKind.False);
        return new ToolbarOptions(showLabels,
            Named(entry, IconSizeKey, ToolbarIconSize.Normal),
            Named(entry, SpacingKey, ToolbarSpacing.Normal));
    }

    /// <summary>The value of a key that names one of <typeparamref name="T"/>'s values, or <paramref name="fallback"/> if it doesn't.</summary>
    private static T Named<T>(JsonElement entry, string key, T fallback) where T : struct, Enum =>
        entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
        && Enum.TryParse(value.GetString(), ignoreCase: true, out T parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;

    /// <summary>
    /// Saves the items for this toolbar and leaves how it looks as it is. An editor passes on the IDs it doesn't
    /// know along with the others, because they may be actions a newer build has. An empty list is a layout too:
    /// a toolbar with nothing on it.
    /// </summary>
    public void Set(string toolbar, IEnumerable<string> items) => Set(toolbar, items, GetOptions(toolbar));

    /// <summary>Saves the items (including parameterised items, issue #530) for this toolbar and leaves how it looks as it is.</summary>
    public void SetItems(string toolbar, IEnumerable<ToolbarItem> items) => SetItems(toolbar, items, GetOptions(toolbar));

    /// <summary>
    /// Saves the items and the look of this toolbar. <paramref name="items"/> of null means the built-in items,
    /// which a later build's new actions join. Saving the built-in items with the default look is the same as
    /// <see cref="Reset"/>.
    /// </summary>
    public void Set(string toolbar, IEnumerable<string>? items, ToolbarOptions options) =>
        SetItems(toolbar, items?.Select(id => new ToolbarItem(id)), options);

    /// <summary>
    /// Saves the items (plain strings and parameterised item objects, issue #530) and the look of this toolbar.
    /// Unknown keys on both the toolbar object and individual item objects are preserved.
    /// </summary>
    public void SetItems(string toolbar, IEnumerable<ToolbarItem>? items, ToolbarOptions options)
    {
        var entry = new JsonObject();
        // Keys from a newer build stay where they were.
        if (Entry(toolbar) is { ValueKind: JsonValueKind.Object } old)
            foreach (var property in old.EnumerateObject())
                if (property.Name is not (ItemsKey or ShowLabelsKey or IconSizeKey or SpacingKey))
                    entry[property.Name] = JsonNode.Parse(property.Value.GetRawText());

        if (items is not null)
            entry[ItemsKey] = new JsonArray(items.Select(SerializeItem).ToArray());
        if (!options.ShowLabels) entry[ShowLabelsKey] = false;
        if (options.IconSize != ToolbarIconSize.Normal) entry[IconSizeKey] = options.IconSize.ToString().ToLowerInvariant();
        if (options.Spacing != ToolbarSpacing.Normal) entry[SpacingKey] = options.Spacing.ToString().ToLowerInvariant();

        if (entry.Count == 0)
        {
            Reset(toolbar);
            return;
        }

        // Items alone are written as a plain list, which is also what a build from before #454 reads.
        var value = entry.Count == 1 && items is not null ? entry[ItemsKey]! : entry;
        (settings.Toolbars ??= [])[toolbar] = JsonSerializer.SerializeToElement(value);
        save();
        Changed?.Invoke(this, toolbar);
    }

    private static JsonNode? SerializeItem(ToolbarItem item)
    {
        if (item.IsPlainString) return JsonValue.Create(item.Id);

        var obj = new JsonObject { [ActionKey] = item.Id };
        if (item.Parameter is not null) obj[ParamKey] = item.Parameter;
        if (!string.IsNullOrWhiteSpace(item.Label)) obj[LabelKey] = item.Label;
        if (item.Extra is not null)
            foreach (var (key, raw) in item.Extra)
                obj[key] = JsonNode.Parse(raw);
        return obj;
    }

    /// <summary>Goes back to this toolbar's built-in layout and look. Does nothing if it has no saved entry.</summary>
    public void Reset(string toolbar)
    {
        if (settings.Toolbars?.Remove(toolbar) != true) return;
        if (settings.Toolbars.Count == 0) settings.Toolbars = null;
        save();
        Changed?.Invoke(this, toolbar);
    }

    private JsonElement? Entry(string toolbar) =>
        settings.Toolbars?.TryGetValue(toolbar, out var value) == true ? value : null;

    /// <summary>
    /// The items in a toolbar's entry, or null if it has none. Each element may be a plain string or an object
    /// <c>{"action": "...", "param": "...", "label": "..."}</c> (issue #530; unknown keys on the object are kept).
    /// Anything else counts as none, so a typo costs the layout and not the rest of the settings.
    /// </summary>
    private static IReadOnlyList<ToolbarItem>? ParseItems(JsonElement? entry)
    {
        var list = entry switch
        {
            { ValueKind: JsonValueKind.Array } e => e,
            { ValueKind: JsonValueKind.Object } e when e.TryGetProperty(ItemsKey, out var items) => items,
            _ => default(JsonElement?),
        };
        if (list is not { ValueKind: JsonValueKind.Array } array) return null;

        var result = new List<ToolbarItem>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(new ToolbarItem(item.GetString()!));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (!item.TryGetProperty(ActionKey, out var actionProp) || actionProp.ValueKind != JsonValueKind.String)
                    return null;
                var actionId = actionProp.GetString();
                if (string.IsNullOrEmpty(actionId)) return null;

                string? param = null;
                if (item.TryGetProperty(ParamKey, out var paramProp) && paramProp.ValueKind != JsonValueKind.Null)
                {
                    if (paramProp.ValueKind != JsonValueKind.String) return null;
                    param = paramProp.GetString();
                }

                string? label = null;
                if (item.TryGetProperty(LabelKey, out var labelProp) && labelProp.ValueKind != JsonValueKind.Null)
                {
                    if (labelProp.ValueKind != JsonValueKind.String) return null;
                    label = labelProp.GetString();
                }

                Dictionary<string, string>? extra = null;
                foreach (var prop in item.EnumerateObject())
                {
                    if (prop.Name is ActionKey or ParamKey or LabelKey) continue;
                    var normalized = JsonNode.Parse(prop.Value.GetRawText())?.ToJsonString() ?? prop.Value.GetRawText();
                    (extra ??= new Dictionary<string, string>(StringComparer.Ordinal))[prop.Name] = normalized;
                }

                result.Add(new ToolbarItem(actionId, param, label, extra));
            }
            else
            {
                return null;
            }
        }
        return result;
    }
}
