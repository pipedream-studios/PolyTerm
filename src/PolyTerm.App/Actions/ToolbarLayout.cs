namespace PolyTerm.App.Actions;

/// <summary>A vertical line between groups of toolbar buttons.</summary>
public sealed class ToolbarSeparator;

/// <summary>
/// A toolbar as lists of what to show: <see cref="UiAction"/>s and <see cref="ToolbarSeparator"/>s, in a
/// left-aligned group and a right-aligned one.
/// </summary>
public sealed record ToolbarLayout(IReadOnlyList<object> Left, IReadOnlyList<object> Right)
{
    /// <summary>Layout item for a separator.</summary>
    public const string Separator = "separator";

    /// <summary>Layout item that right-aligns everything after it.</summary>
    public const string Spacer = "spacer";

    /// <summary>The main toolbar's built-in layout.</summary>
    public static IReadOnlyList<string> DefaultMain { get; } =
    [
        "action.connection.new", "action.connection.quick", "action.shell.new", Separator,
        "action.sftp.toggle", "action.recording.start", "action.recording.pause", "action.recording.resume",
        "action.recording.stop", Separator,
        "action.broadcast.toggle", "action.macros.manage",
        Spacer, "action.app.exit",
    ];

    /// <summary>Builds a layout from its item list: action IDs, <see cref="Separator"/> and <see cref="Spacer"/>. Throws on an ID the registry doesn't have.</summary>
    public static ToolbarLayout Build(ActionRegistry registry, IEnumerable<string> items)
    {
        List<object> left = [], right = [];
        var target = left;
        foreach (var item in items)
        {
            if (item == Spacer) target = right;
            else target.Add(item == Separator ? new ToolbarSeparator() : registry[item]);
        }
        return new ToolbarLayout(left, right);
    }
}
