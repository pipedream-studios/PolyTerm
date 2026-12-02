using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.Actions;

/// <summary>One line in the Customise toolbar dialog: an action, a separator, the spacer, or an item this build doesn't know.</summary>
public sealed record ToolbarEntry(string Id, string Title, string Detail)
{
    // SPIKE #473: what a tile in the edit strip and the palette draws.
    public string? IconId { get; init; }
    public string? Glyph { get; init; }

    public bool IsSeparator => Id == ToolbarLayout.Separator;
    public bool IsSpacer => Id == ToolbarLayout.Spacer;
}

/// <summary>
/// What the Customise toolbar dialog edits (issue #454): the toolbar's items as a <see cref="Current"/> list, the
/// actions that aren't on it as an <see cref="Available"/> list, and how it looks. Nothing here is saved; the
/// dialog hands <see cref="ToItems"/> and <see cref="Options"/> to <see cref="ToolbarLayoutStore"/> on OK.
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
    private readonly IReadOnlyList<string> _builtIn;
    private readonly List<ToolbarEntry> _all;
    private readonly HashSet<string> _offered;
    private readonly ToolbarEntry _spacer;

    /// <summary>The dialog's title.</summary>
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

    /// <summary>Whether there is no spacer yet. A toolbar has one: it right-aligns what follows it.</summary>
    public bool CanAddSpacer => !Current.Any(e => e.IsSpacer);

    /// <param name="toolbar">Which toolbar this edits (<see cref="UiAction.Toolbar"/>): only its actions are offered.</param>
    public ToolbarEditor(ActionRegistry registry, IReadOnlyList<string> items, ToolbarOptions options, IReadOnlyList<string> builtIn,
        string toolbar = ToolbarLayoutStore.Main)
    {
        _builtIn = builtIn;
        _all = registry.Actions.Select(a => new ToolbarEntry(a.Id, a.Label, a.Id) { IconId = a.IconId, Glyph = a.Glyph }).ToList();
        _offered = registry.Actions.Where(a => a.OfferedOnToolbar && a.Toolbar == toolbar).Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
        var sftp = toolbar == ToolbarLayoutStore.Sftp;
        _spacer = sftp
            ? new ToolbarEntry(ToolbarLayout.Spacer, "Spacer", "The path box fills it, and everything after it is right-aligned")
            : DefaultSpacer;
        Title = sftp ? "Customise SFTP Toolbar" : "Customise Toolbar";
        ShowLabelsText = sftp ? "Show _labels beside the icons" : "Show _labels under the icons";
        Load(items, options);
    }

    /// <summary>The toolbar's items as <see cref="ToolbarLayoutStore"/> saves them, unknown IDs included.</summary>
    public IReadOnlyList<string> ToItems() => Current.Select(e => e.Id).ToList();

    /// <summary>The look the editor has.</summary>
    public ToolbarOptions Options => new(ShowLabels, IconSize);

    /// <summary>Whether the toolbar is as it is when nothing is saved: the built-in items and the default look.</summary>
    public bool IsDefault => Options.IsDefault && ToItems().SequenceEqual(_builtIn);

    /// <summary>Goes back to the built-in items and the default look, here only: nothing is saved until the dialog is accepted.</summary>
    public void ResetToDefault() => Load(_builtIn, ToolbarOptions.Default);

    /// <summary>
    /// Puts an entry from <see cref="Available"/> on the toolbar, after the item at <paramref name="after"/> (or at
    /// the end, if that is -1). Returns where it went.
    /// </summary>
    public int Add(ToolbarEntry entry, int after = -1)
    {
        if (!Available.Remove(entry)) throw new ArgumentException("That action is on the toolbar already.", nameof(entry));
        return Insert(entry, after);
    }

    // SPIKE #473: Add(entry, after) can't put an entry first (after = -1 means "at the end"), so drops need these.
    /// <summary>Puts an entry from <see cref="Available"/> on the toolbar so it ends up at <paramref name="index"/> (clamped to the ends). Returns where it went.</summary>
    public int AddAt(ToolbarEntry entry, int index)
    {
        if (!Available.Remove(entry)) throw new ArgumentException("That action is on the toolbar already.", nameof(entry));
        var at = Math.Clamp(index, 0, Current.Count);
        Current.Insert(at, entry);
        return at;
    }

    /// <summary>Moves the item at <paramref name="from"/> to the gap before the item currently at <paramref name="gap"/> (0 to <c>Count</c>). Returns where it is now.</summary>
    public int MoveToGap(int from, int gap)
    {
        if (from < 0 || from >= Current.Count) return from;
        var to = Math.Clamp(gap > from ? gap - 1 : gap, 0, Current.Count - 1);
        if (to != from) Current.Move(from, to);
        return to;
    }

    /// <summary>Puts a separator after the item at <paramref name="after"/>, or at the end if that is -1. Returns where it went.</summary>
    public int AddSeparator(int after = -1) => Insert(SeparatorEntry, after);

    // SPIKE #473
    public static ToolbarEntry SeparatorEntry { get; } = new(ToolbarLayout.Separator, "Separator", "A vertical line") { Glyph = "│" };

    /// <summary>The spacer, as a tile to drag in the palette.</summary>
    public ToolbarEntry SpacerEntry => _spacer;

    /// <summary>Puts a separator so it ends up at <paramref name="index"/>. Returns where it went.</summary>
    public int AddSeparatorAt(int index) { var at = Math.Clamp(index, 0, Current.Count); Current.Insert(at, SeparatorEntry); return at; }

    /// <summary>Puts the spacer so it ends up at <paramref name="index"/>, or returns -1 if the toolbar has one already.</summary>
    public int AddSpacerAt(int index)
    {
        if (!CanAddSpacer) return -1;
        var at = Math.Clamp(index, 0, Current.Count);
        Current.Insert(at, _spacer);
        OnPropertyChanged(nameof(CanAddSpacer));
        return at;
    }

    /// <summary>Puts the spacer after the item at <paramref name="after"/>, or at the end if that is -1. Returns where it went, or -1 if the toolbar has one already.</summary>
    public int AddSpacer(int after = -1) => CanAddSpacer ? Insert(_spacer, after) : -1;

    /// <summary>Takes the item at <paramref name="index"/> off the toolbar. An action goes back to <see cref="Available"/>.</summary>
    public void Remove(int index)
    {
        var entry = Current[index];
        Current.RemoveAt(index);
        if (entry.IsSpacer) OnPropertyChanged(nameof(CanAddSpacer));
        if (_all.Find(a => a.Id == entry.Id) is { } known && _offered.Contains(known.Id) && !Current.Any(e => e.Id == entry.Id))
            Available.Insert(Available.Count(a => _all.IndexOf(a) < _all.IndexOf(known)), known);
    }

    /// <summary>Moves the item at <paramref name="index"/> one place towards the start. Returns where it is now.</summary>
    public int MoveUp(int index) => Move(index, index - 1);

    /// <summary>Moves the item at <paramref name="index"/> one place towards the end. Returns where it is now.</summary>
    public int MoveDown(int index) => Move(index, index + 1);

    private static ToolbarEntry DefaultSpacer { get; } =
        new(ToolbarLayout.Spacer, "Spacer", "Everything after it is right-aligned") { Glyph = "⇹" };

    private int Move(int index, int to)
    {
        if (index < 0 || index >= Current.Count || to < 0 || to >= Current.Count) return index;
        Current.Move(index, to);
        return to;
    }

    private int Insert(ToolbarEntry entry, int after)
    {
        var at = after < 0 || after >= Current.Count ? Current.Count : after + 1;
        Current.Insert(at, entry);
        if (entry.IsSpacer) OnPropertyChanged(nameof(CanAddSpacer));
        return at;
    }

    private void Load(IReadOnlyList<string> items, ToolbarOptions options)
    {
        Current.Clear();
        foreach (var id in items)
        {
            Current.Add(id switch
            {
                ToolbarLayout.Separator => SeparatorEntry,
                ToolbarLayout.Spacer    => _spacer,
                _ => _all.Find(a => a.Id == id)
                     ?? new ToolbarEntry(id, id, "Not in this version of PolyTerm. It stays on the toolbar until you remove it."),
            });
        }

        Available.Clear();
        foreach (var entry in _all)
            if (_offered.Contains(entry.Id) && !items.Contains(entry.Id)) Available.Add(entry);

        ShowLabels = options.ShowLabels;
        IconSize   = options.IconSize;
        OnPropertyChanged(nameof(CanAddSpacer));
    }
}
