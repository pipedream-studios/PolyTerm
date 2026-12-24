using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// A named, coloured group of session tabs (issue #723). Its name is its identity, compared without regard to case, so
/// <see cref="TabGroups"/> makes and renames groups. Which tabs are in it is <see cref="SessionTabViewModel.Group"/>.
/// </summary>
public sealed partial class TabGroup : ObservableObject
{
    internal TabGroup(string name, string color)
    {
        _name  = name;
        _color = color;
    }

    /// <summary>Never empty. Change it with <see cref="TabGroups.Rename"/>, which keeps names unique.</summary>
    [ObservableProperty] private string _name;

    /// <summary>A <see cref="TabColors"/> name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ColorKey))]
    private string _color;

    /// <summary>The colour settings had for this group, if this build doesn't know it. Kept until another is chosen.</summary>
    internal string? UnknownColor { get; set; }

    /// <summary>The colour to write to settings.</summary>
    internal string SavedColor => UnknownColor ?? Color;

    partial void OnColorChanged(string value) => UnknownColor = null;

    /// <summary>The colour token for <see cref="Color"/>.</summary>
    public string? ColorKey => TabColors.ResourceKey(Color);

    public override string ToString() => Name;
}
