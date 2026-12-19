using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.Actions;

/// <summary>
/// One tile when a toolbar is edited by dragging: an action, a parameterised action (template or bound, issue #530),
/// a separator, the spacer, or an item this build doesn't know.
/// </summary>
public sealed record ToolbarEntry(string Id, string Title, string Detail)
{
    /// <summary>The icon to draw on a tile, as <see cref="UiAction.IconId"/> says; null for a separator, the spacer and unknown items.</summary>
    public string? IconId { get; init; }

    /// <summary>What a tile shows if no icon set has <see cref="IconId"/>.</summary>
    public string? Glyph { get; init; }

    /// <summary>Which of the icon and text a button shows on the SFTP toolbar, as <see cref="UiAction.Compact"/> says.</summary>
    public CompactButton Compact { get; init; }

    /// <summary>The saved parameter value for a bound parameterised tile, or null for plain actions, templates and layout items.</summary>
    public string? Parameter { get; init; }

    /// <summary>Optional cached label saved in settings so a missing target still names what it pointed to.</summary>
    public string? SavedLabel { get; init; }

    /// <summary>Unknown JSON keys preserved from a saved item object (key -> raw JSON text).</summary>
    public IReadOnlyDictionary<string, string>? Extra { get; init; }

    /// <summary>True on a palette tile for a parameterised action that prompts for a value when added.</summary>
    public bool IsParameterisedTemplate { get; init; }

    /// <summary>True on a toolbar tile whose parameterised target no longer exists.</summary>
    public bool IsUnavailable { get; init; }

    public bool IsParameterised => Parameter is not null;
    public bool IsSeparator => Id == ToolbarLayout.Separator && Parameter is null && Extra is null;
    public bool IsSpacer => Id == ToolbarLayout.Spacer && Parameter is null && Extra is null;
}

/// <summary>
/// What editing a toolbar changes (issues #454, #473 and #475): the toolbar's items as a <see cref="Current"/> list,
/// the actions that aren't on it as an <see cref="Available"/> list, and how it looks. Nothing here is saved; the
/// main window hands <see cref="ToItems"/> and <see cref="Options"/> to <see cref="ToolbarLayoutStore"/> on Done.
/// </summary>
/// <remarks>
/// Items the registry doesn't know (from a newer build) stay in <see cref="Current"/>, marked as such, so saving
/// doesn't lose them and they can still be moved or removed. A new action an update adds is in
/// <see cref="Available"/>, and nothing puts it on a saved layout. Actions that aren't
/// <see cref="UiAction.OfferedOnToolbar"/> are never in <see cref="Available"/>, but one a saved layout names
/// stays on the toolbar until it is removed, and then isn't offered back.
/// </remarks>
public sealed partial class ToolbarEditor : ObservableObject
{
    private readonly ActionRegistry _registry;
    private readonly IReadOnlyList<ToolbarItem> _builtIn;
    private readonly List<ToolbarEntry> _all;
    private readonly HashSet<string> _offered;
    private readonly ToolbarEntry _spacer;

    /// <summary>Which toolbar this edits: <see cref="ToolbarLayoutStore.Main"/> or <see cref="ToolbarLayoutStore.Sftp"/>.</summary>
    public string Toolbar { get; }

    /// <summary>Whether this edits the SFTP browser's toolbar, whose buttons sit either side of the path box.</summary>
    public bool IsSftp => Toolbar == ToolbarLayoutStore.Sftp;

    /// <summary>The edit window's title.</summary>
    public string Title { get; }

    /// <summary>The label of the Show labels box, which says where the text sits.</summary>
    public string ShowLabelsText { get; }

    /// <summary>The toolbar's items, in order.</summary>
    public ObservableCollection<ToolbarEntry> Current { get; } = [];

    /// <summary>The actions that aren't on the toolbar, in the order of the registry.</summary>
    public ObservableCollection<ToolbarEntry> Available { get; } = [];

    /// <summary>Whether the short text shows under each icon.</summary>
    [ObservableProperty] private bool _showLabels;

    /// <summary>How big the icons are.</summary>
    [ObservableProperty] private ToolbarIconSize _iconSize;

    /// <summary>How much room there is round and between the buttons (issue #478).</summary>
    [ObservableProperty] private ToolbarSpacing _spacing;

    /// <summary>
    /// The item of <see cref="Current"/> chosen with the keyboard (issue #477): what the keys on the toolbar move or
    /// take off, and what <see cref="AddAfterChosen"/> adds after. -1 when none is, and then adding goes at the end.
    /// It follows its item as items are added, moved and taken off, by key or by drag.
    /// </summary>
    [ObservableProperty] private int _chosen = -1;

    /// <summary>Whether there is no spacer yet. A toolbar has one: it right-aligns what follows it.</summary>
    public bool CanAddSpacer => !Current.Any(e => e.IsSpacer);

    /// <summary>
    /// Puts <paramref name="entry"/> (an action from <see cref="Available"/>, a separator or the spacer) on the
    /// toolbar after the <see cref="Chosen"/> item, or at the end if none is, and chooses it, so adding again goes
    /// after it. Returns where it went, or -1 if it can't go on (a second spacer, or an action on the toolbar already).
    /// </summary>
    public int AddAfterChosen(ToolbarEntry entry)
    {
        if (entry.IsParameterisedTemplate) return -1;
        var gap = Chosen < 0 ? Current.Count : Chosen + 1;
        var at = entry.IsSeparator ? AddSeparatorAt(gap)
            : entry.IsSpacer ? AddSpacerAt(gap)
            : Available.Contains(entry) ? AddAt(entry, gap)
            : -1;
        if (at >= 0) Chosen = at;
        return at;
    }

    /// <summary>The parameter specification for a parameterised action ID, or null if not parameterised.</summary>
    public ActionParameterSpec? GetParameterSpec(string actionId) => _registry.Find(actionId)?.ParameterSpec;

    /// <summary>Whether the toolbar already contains an item with this action ID and parameter value.</summary>
    public bool HasItem(string actionId, string? parameter) =>
        Current.Any(e => e.Id == actionId && string.Equals(e.Parameter, parameter, StringComparison.Ordinal));

    /// <summary>The choices for <paramref name="actionId"/> that are not already on the toolbar.</summary>
    public IReadOnlyList<ActionParameterChoice> GetAvailableChoices(string actionId) =>
        GetParameterSpec(actionId)?.GetChoices().Where(c => !HasItem(actionId, c.Value)).ToList() ?? [];

    /// <summary>
    /// Adds a bound parameterised action at <paramref name="index"/> (issue #530). Returns where it went, or -1 if
    /// the action isn't parameterised or the same <c>(actionId, choice.Value)</c> is already on the toolbar.
    /// </summary>
    public int AddParameterisedAt(string actionId, ActionParameterChoice choice, int index)
    {
        if (_registry.Find(actionId) is not { IsParameterised: true } action) return -1;
        if (HasItem(actionId, choice.Value)) return -1;
        var entry = new ToolbarEntry(action.Id, choice.Label, choice.ToolTip)
        {
            Parameter  = choice.Value,
            SavedLabel = choice.Label,
            IconId     = choice.IconId ?? action.IconId,
            Glyph      = choice.Glyph ?? action.Glyph,
            Compact    = action.Compact,
        };
        return InsertAt(entry, index);
    }

    /// <summary>
    /// Adds a bound parameterised action after the <see cref="Chosen"/> item (or at the end if none is) and chooses it.
    /// Returns where it went, or -1 if it could not be added.
    /// </summary>
    public int AddParameterisedAfterChosen(string actionId, ActionParameterChoice choice)
    {
        var gap = Chosen < 0 ? Current.Count : Chosen + 1;
        var at = AddParameterisedAt(actionId, choice, gap);
        if (at >= 0) Chosen = at;
        return at;
    }

    /// <param name="toolbar">Which toolbar this edits (<see cref="UiAction.Toolbar"/>): only its actions are offered.</param>
    public ToolbarEditor(ActionRegistry registry, IReadOnlyList<string> items, ToolbarOptions options, IReadOnlyList<string> builtIn,
        string toolbar = ToolbarLayoutStore.Main)
        : this(registry, items.Select(id => new ToolbarItem(id)).ToList(), options, builtIn.Select(id => new ToolbarItem(id)).ToList(), toolbar)
    {
    }

    /// <param name="toolbar">Which toolbar this edits (<see cref="UiAction.Toolbar"/>): only its actions are offered.</param>
    public ToolbarEditor(ActionRegistry registry, IReadOnlyList<ToolbarItem> items, ToolbarOptions options, IReadOnlyList<ToolbarItem> builtIn,
        string toolbar = ToolbarLayoutStore.Main)
    {
        _registry = registry;
        _builtIn = builtIn;
        Toolbar = toolbar;
        _all = registry.Actions
            // The detail is what the action does (its tooltip): a tile shows it on hover, and screen readers read it
            // (issue #477). It was the action's ID while the Customise dialog listed that under each name.
            .Select(a => new ToolbarEntry(a.Id, a.Label, a.ToolTip)
            {
                IconId                  = a.IconId,
                Glyph                   = a.Glyph,
                Compact                 = a.Compact,
                IsParameterisedTemplate = a.IsParameterised,
            })
            .ToList();
        _offered = registry.Actions.Where(a => a.OfferedOnToolbar && a.Toolbar == toolbar).Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
        var sftp = IsSftp;
        // On the SFTP toolbar the spacer is the path box (issue #475): it is offered, added and removed as that.
        _spacer = sftp
            ? new ToolbarEntry(ToolbarLayout.Spacer, "Path box", "Where you type a path to go to. It takes the room the buttons leave, and what comes after it is right-aligned.") { Glyph = PathBoxGlyph }
            : DefaultSpacer;
        Title = sftp ? "Edit SFTP Toolbar" : "Edit Toolbar";
        ShowLabelsText = sftp ? "Show _labels beside the icons" : "Show _labels under the icons";
        Load(items, options);
    }

    /// <summary>The toolbar's item IDs (plain view; use <see cref="ToToolbarItems"/> to include parameterised items).</summary>
    public IReadOnlyList<string> ToItems() => Current.Select(e => e.Id).ToList();

    /// <summary>The toolbar's items as <see cref="ToolbarLayoutStore"/> saves them, parameterised items and unknown keys included.</summary>
    public IReadOnlyList<ToolbarItem> ToToolbarItems() =>
        Current.Select(e => new ToolbarItem(e.Id, e.Parameter, e.SavedLabel, e.Extra)).ToList();

    /// <summary>The look the editor has.</summary>
    public ToolbarOptions Options => new(ShowLabels, IconSize, Spacing);

    /// <summary>Whether the toolbar is as it is when nothing is saved: the built-in items and the default look.</summary>
    public bool IsDefault => Options.IsDefault && ToToolbarItems().SequenceEqual(_builtIn);

    /// <summary>Goes back to the built-in items and the default look, here only: nothing is saved until the edit is accepted.</summary>
    public void ResetToDefault() => Load(_builtIn, ToolbarOptions.Default);

    /// <summary>
    /// Puts an entry from <see cref="Available"/> on the toolbar, after the item at <paramref name="after"/> (or at
    /// the end, if that is -1). Returns where it went.
    /// </summary>
    public int Add(ToolbarEntry entry, int after = -1)
    {
        if (entry.IsParameterisedTemplate) throw new ArgumentException("Choose a parameter value before adding this action.", nameof(entry));
        if (!Available.Remove(entry)) throw new ArgumentException("That action is on the toolbar already.", nameof(entry));
        return Insert(entry, after);
    }

    /// <summary>Puts a separator after the item at <paramref name="after"/>, or at the end if that is -1. Returns where it went.</summary>
    public int AddSeparator(int after = -1) => Insert(SeparatorEntry, after);

    /// <summary>
    /// Puts an entry from <see cref="Available"/> on the toolbar so that it ends up at <paramref name="index"/>
    /// (a drop: the index is the gap it went into, and is kept within the toolbar). Returns where it went.
    /// </summary>
    public int AddAt(ToolbarEntry entry, int index)
    {
        if (entry.IsParameterisedTemplate) throw new ArgumentException("Choose a parameter value before adding this action.", nameof(entry));
        if (!Available.Remove(entry)) throw new ArgumentException("That action is on the toolbar already.", nameof(entry));
        return InsertAt(entry, index);
    }

    /// <summary>Puts a separator so that it ends up at <paramref name="index"/>. Returns where it went.</summary>
    public int AddSeparatorAt(int index) => InsertAt(SeparatorEntry, index);

    /// <summary>Puts the spacer so that it ends up at <paramref name="index"/>. Returns where it went, or -1 if the toolbar has one already.</summary>
    public int AddSpacerAt(int index) => CanAddSpacer ? InsertAt(_spacer, index) : -1;

    /// <summary>
    /// Moves the item at <paramref name="from"/> into the gap before the item that is at <paramref name="gap"/> now
    /// (0 to <c>Count</c>, where <c>Count</c> is the end). Returns where the item is afterwards.
    /// </summary>
    public int MoveToGap(int from, int gap)
    {
        if (from < 0 || from >= Current.Count) return from;
        return Move(from, Math.Clamp(gap > from ? gap - 1 : gap, 0, Current.Count - 1));
    }

    /// <summary>The entry for a separator, which is the same wherever it goes.</summary>
    public static ToolbarEntry SeparatorEntry { get; } = new(ToolbarLayout.Separator, "Separator", "A vertical line") { Glyph = "│" };

    /// <summary>The entry for the spacer, as it is listed here.</summary>
    public ToolbarEntry SpacerEntry => _spacer;

    /// <summary>Puts the spacer after the item at <paramref name="after"/>, or at the end if that is -1. Returns where it went, or -1 if the toolbar has one already.</summary>
    public int AddSpacer(int after = -1) => CanAddSpacer ? Insert(_spacer, after) : -1;

    /// <summary>Takes the item at <paramref name="index"/> off the toolbar. An action goes back to <see cref="Available"/>.</summary>
    public void Remove(int index)
    {
        var entry = Current[index];
        Current.RemoveAt(index);
        // The chosen item keeps its place; if it was this one, the item that takes its place is chosen.
        if (index < Chosen) Chosen--;
        else if (index == Chosen) Chosen = Math.Min(index, Current.Count - 1);
        if (entry.IsSpacer) OnPropertyChanged(nameof(CanAddSpacer));
        if (!entry.IsParameterised && _all.Find(a => a.Id == entry.Id && !a.IsParameterisedTemplate) is { } known
            && _offered.Contains(known.Id) && !Current.Any(e => e.Id == entry.Id && !e.IsParameterised))
            Available.Insert(Available.Count(a => _all.IndexOf(a) < _all.IndexOf(known)), known);
    }

    /// <summary>Moves the item at <paramref name="index"/> one place towards the start. Returns where it is now.</summary>
    public int MoveUp(int index) => Move(index, index - 1);

    /// <summary>Moves the item at <paramref name="index"/> one place towards the end. Returns where it is now.</summary>
    public int MoveDown(int index) => Move(index, index + 1);

    private const string SpacerGlyph = "⇹";

    /// <summary>A box, for the path box's tile.</summary>
    private const string PathBoxGlyph = "▭";

    private static ToolbarEntry DefaultSpacer { get; } =
        new(ToolbarLayout.Spacer, "Spacer", "Everything after it is right-aligned") { Glyph = SpacerGlyph };

    private int Move(int index, int to)
    {
        if (index < 0 || index >= Current.Count || to < 0 || to >= Current.Count) return index;
        Current.Move(index, to);
        if (Chosen == index) Chosen = to;
        else if (index < Chosen && to >= Chosen) Chosen--;
        else if (index > Chosen && to <= Chosen && Chosen >= 0) Chosen++;
        return to;
    }

    private int Insert(ToolbarEntry entry, int after) =>
        InsertAt(entry, after < 0 || after >= Current.Count ? Current.Count : after + 1);

    private int InsertAt(ToolbarEntry entry, int index)
    {
        var at = Math.Clamp(index, 0, Current.Count);
        Current.Insert(at, entry);
        if (Chosen >= 0 && at <= Chosen) Chosen++;
        if (entry.IsSpacer) OnPropertyChanged(nameof(CanAddSpacer));
        return at;
    }

    private void Load(IReadOnlyList<ToolbarItem> items, ToolbarOptions options)
    {
        Chosen = -1;
        Current.Clear();
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                Current.Add(SeparatorEntry);
            }
            else if (item.IsSpacer)
            {
                Current.Add(_spacer);
            }
            else if (item.Parameter is not null && _registry.Find(item.Id) is { ParameterSpec: { } spec } template)
            {
                if (spec.Resolve(item.Parameter) is { } choice)
                {
                    Current.Add(new ToolbarEntry(template.Id, choice.Label, choice.ToolTip)
                    {
                        Parameter  = item.Parameter,
                        SavedLabel = choice.Label,
                        Extra      = item.Extra,
                        IconId     = choice.IconId ?? template.IconId,
                        Glyph      = choice.Glyph ?? template.Glyph,
                        Compact    = template.Compact,
                    });
                }
                else
                {
                    Current.Add(new ToolbarEntry(
                        template.Id,
                        !string.IsNullOrWhiteSpace(item.Label) ? item.Label : spec.MissingLabel,
                        spec.MissingToolTip)
                    {
                        Parameter     = item.Parameter,
                        SavedLabel    = item.Label,
                        Extra         = item.Extra,
                        IconId        = template.IconId,
                        Glyph         = template.Glyph,
                        Compact       = template.Compact,
                        IsUnavailable = true,
                    });
                }
            }
            else if (item.Parameter is null && _all.Find(a => a.Id == item.Id && !a.IsParameterisedTemplate) is { } known)
            {
                Current.Add(item.Extra is null ? known : known with { Extra = item.Extra });
            }
            else
            {
                Current.Add(new ToolbarEntry(
                    item.Id,
                    !string.IsNullOrWhiteSpace(item.Label) ? item.Label : item.Id,
                    "Not in this version of PolyTerm. It stays on the toolbar until you remove it.")
                {
                    Parameter  = item.Parameter,
                    SavedLabel = item.Label,
                    Extra      = item.Extra,
                });
            }
        }

        Available.Clear();
        foreach (var entry in _all)
        {
            if (!_offered.Contains(entry.Id)) continue;
            if (entry.IsParameterisedTemplate || !Current.Any(e => e.Id == entry.Id && !e.IsParameterised))
                Available.Add(entry);
        }

        ShowLabels = options.ShowLabels;
        IconSize   = options.IconSize;
        Spacing    = options.Spacing;
        OnPropertyChanged(nameof(CanAddSpacer));
    }
}
