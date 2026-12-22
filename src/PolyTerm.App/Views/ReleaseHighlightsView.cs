using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using PolyTerm.App.Updates;

namespace PolyTerm.App.Views;

/// <summary>
/// Draws a release's highlights (issue #687) with ordinary controls, so they follow the theme and the interface font.
/// </summary>
internal sealed class ReleaseHighlightsView : StackPanel
{
    private static readonly FontFamily s_code = new("Consolas,Menlo,monospace");

    public void Show(IReadOnlyList<NoteBlock> blocks)
    {
        Children.Clear();
        foreach (var block in blocks) Children.Add(Build(block, first: Children.Count == 0));
    }

    private static Control Build(NoteBlock block, bool first)
    {
        var text = new NoteText(block.Text) { TextWrapping = TextWrapping.Wrap };
        foreach (var run in block.Runs) text.Inlines!.Add(Build(run));

        switch (block.Kind)
        {
            case NoteBlockKind.Heading:
                text.FontSize = 14;
                text.FontWeight = FontWeight.SemiBold;
                text.Margin = new Thickness(0, first ? 0 : 12, 0, 4);
                AutomationProperties.SetHeadingLevel(text, 2);
                return text;
            case NoteBlockKind.Bullet:
                var bullet = new TextBlock { Text = "•", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetAccessibilityView(bullet, AccessibilityView.Raw);
                DockPanel.SetDock(bullet, Dock.Left);
                return new DockPanel { Margin = new Thickness(4 + 16 * block.Depth, 2, 0, 2), Children = { bullet, text } };
            case NoteBlockKind.CodeLine:
                text.Margin = new Thickness(4, 0, 0, 0);
                return text;
            default:
                text.Margin = new Thickness(0, 4, 0, 4);
                return text;
        }
    }

    private static Inline Build(NoteRun run)
    {
        if (run.Link is { } link)
        {
            var label = new TextBlock { Text = run.Text, TextWrapping = TextWrapping.Wrap };
            Format(label, run);
            var button = new HyperlinkButton { Content = label, NavigateUri = link, Padding = default };
            AutomationProperties.SetName(button, run.Text);
            ToolTip.SetTip(button, link.AbsoluteUri);
            return new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.TextBottom };
        }

        var inline = new Run(run.Text);
        if (run.Bold) inline.FontWeight = FontWeight.SemiBold;
        if (run.Code) inline.FontFamily = s_code;
        return inline;
    }

    /// <summary>
    /// Text that screen readers get whole. A plain <see cref="TextBlock"/> gives them a placeholder character for each
    /// link, even with an automation name set.
    /// </summary>
    private sealed class NoteText(string spoken) : TextBlock
    {
        protected override Type StyleKeyOverride => typeof(TextBlock);

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this, spoken);

        private sealed class Peer(TextBlock owner, string spoken) : TextBlockAutomationPeer(owner)
        {
            protected override string? GetNameCore() => spoken;
        }
    }

    private static void Format(TextBlock text, NoteRun run)
    {
        if (run.Bold) text.FontWeight = FontWeight.SemiBold;
        if (run.Code) text.FontFamily = s_code;
    }
}
