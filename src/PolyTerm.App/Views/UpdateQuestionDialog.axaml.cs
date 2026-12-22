using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PolyTerm.App.Views;

/// <summary>Asks, once, whether PolyTerm may check for updates by itself (issue #687).</summary>
public sealed partial class UpdateQuestionDialog : Window
{
    public UpdateQuestionDialog() => InitializeComponent();

    /// <summary>
    /// The answer. Closing the dialog counts as no, so that it's only ever asked once. Null if PolyTerm quit with
    /// the question still open, which isn't an answer.
    /// </summary>
    public bool? Answer { get; private set; }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined) Answer ??= false;
    }

    private void Yes_Click(object? sender, RoutedEventArgs e)
    {
        Answer = true;
        Close();
    }

    private void No_Click(object? sender, RoutedEventArgs e) => Close();
}
