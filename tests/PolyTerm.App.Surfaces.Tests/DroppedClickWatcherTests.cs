using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>That only a click whose press never arrived counts as dropped (issue #757).</summary>
public sealed class DroppedClickWatcherTests
{
    private static readonly Point Here = new(50, 50);

    [AvaloniaTheory]
    [InlineData(MouseButton.Left, 1)]
    [InlineData(MouseButton.Right, 0)]
    public void AReleaseWithoutAPress_IsADroppedClick_ForTheLeftButton(MouseButton button, int expected) =>
        Watch((window, _) => window.MouseUp(Here, button)).Should().Be(expected);

    [AvaloniaFact]
    public void AnOrdinaryClick_IsNot_EvenWhenAControlHandlesIt() =>
        Watch((window, _) =>
        {
            window.MouseDown(Here, MouseButton.Left);
            window.MouseUp(Here, MouseButton.Left);
        }).Should().Be(0);

    [AvaloniaFact]
    public void ARightButtonRelease_IsNot_AfterAnEarlierLeftClick() =>
        Watch((window, _) =>
        {
            window.MouseDown(Here, MouseButton.Left);
            window.MouseUp(Here, MouseButton.Left);
            window.MouseUp(Here, MouseButton.Right);
        }).Should().Be(0);

    /// <summary>The click that is sent again must not count as another dropped one.</summary>
    [AvaloniaFact]
    public void EachDroppedClick_CountsOnce() =>
        Watch((window, _) =>
        {
            window.MouseUp(Here, MouseButton.Left);
            window.MouseDown(Here, MouseButton.Left);
            window.MouseUp(Here, MouseButton.Left);
            window.MouseUp(Here, MouseButton.Left);
        }).Should().Be(2);

    /// <summary>A drag that ends on another control must not click that control.</summary>
    [AvaloniaTheory]
    [InlineData(2, 1)]
    [InlineData(40, 0)]
    public void ADragWithoutAPress_IsNot_UnlessItBarelyMoved(double distance, int expected) =>
        Watch((window, setHeld) =>
        {
            window.MouseMove(new Point(5, 5)); // before the press
            setHeld(true);
            window.MouseMove(Here);
            window.MouseMove(Here + new Point(distance, 0));
            setHeld(false);
            window.MouseUp(Here + new Point(distance, 0), MouseButton.Left);
        }).Should().Be(expected);

    [AvaloniaFact]
    public void NothingIsReported_OnceStopped() =>
        Watch((window, _) => window.MouseUp(Here, MouseButton.Left), stop: true).Should().Be(0);

    private static int Watch(Action<Window, Action<bool>> act, bool stop = false)
    {
        var dropped = 0;
        var held = false;
        var window = new Window
        {
            Width = 200, Height = 100,
            Content = new Button { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch },
        };
        window.Show();
        var watcher = new DroppedClickWatcher(window, () => held, () => dropped++);
        try
        {
            if (stop) watcher.Stop();
            act(window, value => held = value);
            return dropped;
        }
        finally
        {
            watcher.Stop();
            window.Close();
        }
    }
}
