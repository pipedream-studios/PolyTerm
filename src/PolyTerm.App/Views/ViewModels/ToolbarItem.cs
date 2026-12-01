using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// SPIKE (#441), throwaway. One entry in a toolbar built from a saved layout: an action's button, or a
/// separator. State (enabled, visible, checked, and for stateful actions the icon and label) is pushed in
/// by the window's action registry whenever the view model it depends on changes.
/// </summary>
public sealed partial class ToolbarItem : ViewModelBase
{
    public required string Id { get; init; }
    public string? AutomationId { get; init; }
    public ICommand? Command { get; init; }
    public bool IsSeparator => Id == "separator";
    public bool IsButton => !IsSeparator;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _tooltip = "";
    [ObservableProperty] private string _iconId = "";
    [ObservableProperty] private string? _fallbackGlyph;
    [ObservableProperty] private IBrush? _iconBrush;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isChecked;
}
