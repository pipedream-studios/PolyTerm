using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PolyTerm.App.Icons;
using PolyTerm.Terminal;

namespace PolyTerm.App.Views;

/// <summary>
/// The small icon in front of a tab's title that shows what its program is doing (issue #869). The icon comes from the
/// icon set and its colour from the theme. Every icon takes the same room, so a tab keeps its width when the state
/// changes. All the working ones turn together, on one timer that runs only while there is one on screen: what a turn
/// costs goes by how often the window is redrawn, not by how many icons there are (measured for issue #863).
/// With animations off in the system's settings they stand still, upright (issue #872).
/// </summary>
public sealed class TabStatusIcon : Decorator
{
    internal const double IconSize = 12;
    private const double DegreesATurn = 45;

    /// <summary>Defines <see cref="State"/>.</summary>
    public static readonly StyledProperty<ProgramState> StateProperty =
        AvaloniaProperty.Register<TabStatusIcon, ProgramState>(nameof(State));

    private static readonly HashSet<TabStatusIcon> s_working = [];
    private static DispatcherTimer? s_timer;
    private static double s_angle;

    /// <summary>Whether animations are off, asked at every step so that a change shows at once; tests replace it.</summary>
    internal static Func<bool> AnimationsAreOff { get; set; } = SystemAnimations.AreOff;

    private readonly IconPresenter _icon = new() { Size = IconSize };
    private readonly RotateTransform _rotation = new();

    public TabStatusIcon()
    {
        Width = IconSize;
        Height = IconSize;
        Child = _icon;
    }

    /// <summary>What to show; <see cref="ProgramState.None"/> shows nothing.</summary>
    public ProgramState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    /// <summary>Whether any icon is turning.</summary>
    internal static bool IsTurning => s_timer is { IsEnabled: true };

    /// <summary>The icon's ID in the icon set, or null for <see cref="ProgramState.None"/>.</summary>
    internal static string? IconIdOf(ProgramState state) => state switch
    {
        ProgramState.Idle    => "tab.idle",
        ProgramState.Working => "tab.working",
        ProgramState.Blocked => "tab.blocked",
        ProgramState.Done    => "tab.done",
        ProgramState.Error   => "tab.error",
        _                    => null,
    };

    private static string ColourKeyOf(ProgramState state) => state switch
    {
        ProgramState.Blocked => "PolyTerm.Status.Warning.Text",
        ProgramState.Done    => "PolyTerm.Status.Success.Text",
        ProgramState.Error   => "PolyTerm.Status.Danger.Text",
        ProgramState.Idle    => "SystemControlForegroundBaseMediumBrush",
        _                    => "SystemControlForegroundBaseHighBrush",
    };

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != StateProperty) return;
        _icon.IsVisible = State != ProgramState.None;
        if (_icon.IsVisible)
        {
            _icon.IconId = IconIdOf(State);
            ThemeResource.SetForegroundKey(_icon, ColourKeyOf(State));
        }
        Turn(this.IsAttachedToVisualTree());
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Turn(true);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The set is static: staying in it would keep this control alive, and the timer running, for good.
        Turn(false);
        base.OnDetachedFromVisualTree(e);
    }

    private void Turn(bool attached)
    {
        if (attached && State == ProgramState.Working)
        {
            s_working.Add(this);
            _icon.RenderTransform = _rotation;
            _rotation.Angle = AnimationsAreOff() ? 0 : s_angle;
        }
        else
        {
            s_working.Remove(this);
            _icon.RenderTransform = null;
        }

        s_timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => TurnAll());
        s_timer.IsEnabled = s_working.Count > 0;
    }

    /// <summary>One step of the animation.</summary>
    internal static void TurnAll()
    {
        // An angle that stays the same draws nothing.
        s_angle = AnimationsAreOff() ? 0 : (s_angle + DegreesATurn) % 360;
        foreach (var icon in s_working)
            if (icon.IsEffectivelyVisible && TopLevel.GetTopLevel(icon) is not Window { WindowState: WindowState.Minimized })
                icon._rotation.Angle = s_angle;
    }
}
