using System.Text.Json;

namespace PolyTerm.App.Actions;

/// <summary>
/// The toolbar layouts saved in settings (<c>toolbars</c>, issue #453): which items each toolbar shows. A toolbar
/// with no saved layout has its built-in one, which also gets any action a later build adds. A saved layout is
/// the person's own, so it only changes when they change it. Raises <see cref="Changed"/> on the UI thread when
/// a layout is set or reset, so the toolbar can rebuild.
/// </summary>
internal sealed class ToolbarLayoutStore(AppSettings settings, Action save)
{
    /// <summary>The name of the main window's toolbar.</summary>
    public const string Main = "main";

    /// <summary>A toolbar's saved layout was set or reset. The argument is the toolbar's name.</summary>
    public event EventHandler<string>? Changed;

    /// <summary>Whether this toolbar has a saved layout.</summary>
    public bool IsCustomised(string toolbar) => Saved(toolbar) is not null;

    /// <summary>This toolbar's saved layout, or <paramref name="builtIn"/> if it has none.</summary>
    public IReadOnlyList<string> Get(string toolbar, IReadOnlyList<string> builtIn) => Saved(toolbar) ?? builtIn;

    /// <summary>
    /// Saves a layout for this toolbar. An editor passes on the IDs it doesn't know along with the others, because
    /// they may be actions a newer build has. An empty list is a layout too: a toolbar with nothing on it.
    /// </summary>
    public void Set(string toolbar, IEnumerable<string> items)
    {
        (settings.Toolbars ??= [])[toolbar] = JsonSerializer.SerializeToElement(items.ToArray());
        save();
        Changed?.Invoke(this, toolbar);
    }

    /// <summary>Goes back to this toolbar's built-in layout. Does nothing if it has no saved one.</summary>
    public void Reset(string toolbar)
    {
        if (settings.Toolbars?.Remove(toolbar) != true) return;
        if (settings.Toolbars.Count == 0) settings.Toolbars = null;
        save();
        Changed?.Invoke(this, toolbar);
    }

    /// <summary>
    /// The saved layout, or null if there is none. A value that isn't a list of strings (the settings file is
    /// meant to be editable by hand) counts as none, so a typo costs the layout and not the rest of the settings.
    /// </summary>
    private IReadOnlyList<string>? Saved(string toolbar)
    {
        if (settings.Toolbars?.TryGetValue(toolbar, out var value) != true || value.ValueKind != JsonValueKind.Array)
            return null;

        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            items.Add(item.GetString()!);
        }
        return items;
    }
}
