using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.Actions;

/// <summary>
/// A vertical line between groups of toolbar buttons. It hides itself while it would sit at the end of a
/// group or next to another line (see <see cref="ToolbarLayout"/>).
/// </summary>
public sealed partial class ToolbarSeparator : ObservableObject
{
    [ObservableProperty] private bool _isVisible = true;
}

/// <summary>
/// A toolbar as lists of what to show: <see cref="UiAction"/>s and <see cref="ToolbarSeparator"/>s, in a
/// left-aligned group and a right-aligned one (issues #449 and #453). It is built from a list of item names,
/// the form <c>toolbars.main</c> has in settings, and follows the actions' visibility while it exists.
/// Dispose it when it is replaced, so it stops following them.
/// </summary>
public sealed class ToolbarLayout : IDisposable
{
    /// <summary>Layout item for a separator.</summary>
    public const string Separator = "separator";

    /// <summary>Layout item that right-aligns everything after it.</summary>
    public const string Spacer = "spacer";

    /// <summary>The main toolbar's built-in layout. Actions added in an update go here, and not into a layout someone has saved.</summary>
    public static IReadOnlyList<string> DefaultMain { get; } =
    [
        "action.connection.new", "action.connection.quick", "action.shell.new", Separator,
        "action.sftp.toggle", "action.recording.start", "action.recording.pause", "action.recording.resume",
        "action.recording.stop", Separator,
        "action.multiview.toggle", "action.broadcast.toggle", "action.macros.manage",
        Spacer, "action.app.exit",
    ];

    /// <summary>
    /// The SFTP browser's built-in layout (issue #457). On this toolbar the <see cref="Spacer"/> is the path box,
    /// which takes the room the buttons leave. With no spacer there is no path box (issue #475).
    /// </summary>
    public static IReadOnlyList<string> DefaultSftp { get; } =
    [
        "action.sftp.up", "action.sftp.refresh",
        Spacer,
        "action.sftp.edit", "action.sftp.rename", "action.sftp.permissions", "action.sftp.delete",
        "action.sftp.newFolder", "action.sftp.download", "action.sftp.upload",
    ];

    private readonly ActionRegistry? _registry;
    private readonly List<UiAction> _watched = [];
    private readonly List<UiAction> _bound = [];

    /// <summary>What the left-aligned group shows, in order.</summary>
    public IReadOnlyList<object> Left { get; }

    /// <summary>What the right-aligned group shows, in order: everything that came after the first <see cref="Spacer"/>.</summary>
    public IReadOnlyList<object> Right { get; }

    /// <summary>Whether the items have a <see cref="Spacer"/>. On the SFTP toolbar that is whether it has a path box.</summary>
    public bool HasSpacer { get; }

    private ToolbarLayout(ActionRegistry registry, List<object> left, List<object> right, bool hasSpacer, List<UiAction> bound)
    {
        _registry = registry;
        Left  = left;
        Right = right;
        HasSpacer = hasSpacer;
        _bound = bound;
    }

    /// <summary>
    /// Builds a layout from a list of plain item names: action IDs, <see cref="Separator"/> and <see cref="Spacer"/>.
    /// </summary>
    public static ToolbarLayout Build(ActionRegistry registry, IEnumerable<string> items) =>
        Build(registry, items.Select(id => new ToolbarItem(id)));

    /// <summary>
    /// Builds a layout from its item list: plain action IDs, parameterised actions (issue #530),
    /// <see cref="Separator"/> and <see cref="Spacer"/>. Items it can't use are left out of what is shown, and the
    /// list itself isn't touched, so a saved layout keeps them:
    /// <list type="bullet">
    /// <item>an ID the registry doesn't have (one from a newer build), or a parameterised action with no value;</item>
    /// <item>an action (with the same parameter value, if any) that is already shown;</item>
    /// <item>a second <see cref="Spacer"/>, since the first already starts the right-aligned group.</item>
    /// </list>
    /// A parameterised action whose saved value no longer exists is still shown, as an unavailable (disabled) button.
    /// </summary>
    public static ToolbarLayout Build(ActionRegistry registry, IEnumerable<ToolbarItem> items)
    {
        List<object> left = [], right = [];
        List<UiAction> bound = [];
        var target = left;
        var shown = new HashSet<(string Id, string? Parameter)>();
        var spaced = false;
        foreach (var item in items)
        {
            if (item.IsSpacer)
            {
                if (spaced) continue;
                spaced = true;
                target = right;
            }
            else if (item.IsSeparator)
            {
                target.Add(new ToolbarSeparator());
            }
            else if (item.Parameter is not null)
            {
                if (shown.Contains(item.IdentityKey)) continue;
                if (registry.Bind(item.Id, item.Parameter, item.Label) is { } boundAction)
                {
                    shown.Add(item.IdentityKey);
                    bound.Add(boundAction);
                    target.Add(boundAction);
                }
            }
            else if (registry.Find(item.Id) is { IsParameterised: false } action && shown.Add(item.IdentityKey))
            {
                target.Add(action);
            }
        }

        var layout = new ToolbarLayout(registry, left, right, spaced, bound);
        layout.Follow(left);
        layout.Follow(right);
        return layout;
    }

    /// <summary>Stops following the actions and unbinds any parameterised actions. What the layout shows stays as it was.</summary>
    public void Dispose()
    {
        foreach (var action in _watched) action.PropertyChanged -= OnActionChanged;
        _watched.Clear();
        if (_registry is not null)
        {
            foreach (var action in _bound) _registry.Unbind(action);
        }
        _bound.Clear();
    }

    private void Follow(List<object> group)
    {
        foreach (var action in group.OfType<UiAction>())
        {
            action.PropertyChanged += OnActionChanged;
            _watched.Add(action);
        }
        ShowSeparators(group);
    }

    private void OnActionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UiAction.IsVisible)) return;
        ShowSeparators(Left);
        ShowSeparators(Right);
    }

    /// <summary>
    /// A separator shows only if something visible comes before it and something visible comes after it, within
    /// its group, and no other separator is already shown in between. That drops the lines at the ends of a
    /// group and the doubled ones left when everything between two lines is hidden.
    /// </summary>
    private static void ShowSeparators(IReadOnlyList<object> group)
    {
        var separators = group.OfType<ToolbarSeparator>().ToList();
        if (separators.Count == 0) return;

        // Forwards: does something visible come before it, since the last separator that had something before it?
        var shown = new Dictionary<ToolbarSeparator, bool>();
        var runHasVisible = false;
        foreach (var item in group)
        {
            if (item is UiAction { IsVisible: true }) runHasVisible = true;
            else if (item is ToolbarSeparator separator)
            {
                shown[separator] = runHasVisible;
                runHasVisible = false;
            }
        }

        // Backwards: and does something visible come after it, before the next separator that shows?
        var visibleAfter = false;
        foreach (var item in group.Reverse())
        {
            if (item is UiAction { IsVisible: true }) visibleAfter = true;
            else if (item is ToolbarSeparator separator)
            {
                shown[separator] &= visibleAfter;
                if (shown[separator]) visibleAfter = false;
            }
        }

        foreach (var separator in separators) separator.IsVisible = shown[separator];
    }
}
