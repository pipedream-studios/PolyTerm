using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.ViewModels;

/// <summary>SPIKE (#606): a named, coloured group of tabs.</summary>
public sealed partial class TabGroup : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ColorKey))] private string? _color;
    public string? ColorKey => TabColors.ResourceKey(Color);
}
