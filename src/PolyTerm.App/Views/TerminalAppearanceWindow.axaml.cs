using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// Terminal appearance settings (View → Terminal Appearance…): font family and size, colour scheme and cursor
/// style, with a live preview. The font list is a "default for this OS" entry, the bundled families, then
/// installed monospace families once a background scan finds them. Save persists via
/// <see cref="App.SetTerminalAppearance"/>, which also applies it to every open terminal tab.
/// </summary>
public sealed partial class TerminalAppearanceWindow : Window
{
    /// <summary>One font dropdown entry: <see cref="Family"/> null is the per-OS default.</summary>
    internal sealed record FontChoice(string Label, string? Family)
    {
        public override string ToString() => Label;
    }

    // The installed-font scan measures every system family; cached for the app's lifetime so reopening
    // this window is instant. Fonts installed while PolyTerm is running show up after a restart.
    private static IReadOnlyList<string>? s_installedCache;

    /// <summary>
    /// The installed-font scan, run on a thread-pool thread by <see cref="LoadInstalledAsync"/>. Tests replace
    /// it (issue #221). Each <c>[AvaloniaFact]</c> gets its own headless app and disposes that app's fonts when
    /// the test ends, but the real scan keeps measuring with them in the background. Reading a disposed font
    /// inside HarfBuzz's native callback can't be caught, so it surfaced as an xUnit catastrophic failure.
    /// </summary>
    internal static Func<IReadOnlyList<string>> ScanInstalledMonospace { get; set; } = TerminalFonts.GetInstalledMonospace;

    private readonly List<FontChoice> _fonts = [];

    public TerminalAppearanceWindow()
    {
        InitializeComponent();

        _fonts.Add(new FontChoice($"Default for this OS ({TerminalFonts.PlatformDefault})", null));
        _fonts.AddRange(TerminalFonts.Bundled.Select(f => new FontChoice(f, f)));

        // A saved installed font must be selectable before the scan finishes (or if it's since been uninstalled).
        var saved = App.Settings.TerminalFontFamily;
        if (saved is { Length: > 0 } && !TerminalFonts.IsBundled(saved))
            _fonts.Add(new FontChoice(saved, saved));

        FontCombo.ItemsSource   = _fonts.ToList();
        FontCombo.SelectedIndex = IndexOf(saved);
        SizeBox.Value           = (decimal)App.Settings.TerminalFontSize;

        ListSchemes(App.Settings.TerminalColorScheme);

        CursorCombo.ItemsSource  = Enum.GetNames<TerminalCursorStyle>();
        CursorCombo.SelectedItem = Enum.TryParse<TerminalCursorStyle>(App.Settings.TerminalCursorStyle, true, out var cursor)
            ? cursor.ToString()
            : nameof(TerminalCursorStyle.Underline);

        UpdatePreview();
        _ = LoadInstalledAsync();

        // What Match theme gives follows a switch of theme or variant, or a scheme being installed, while this is open (issue #681).
        if (App.Themes is { } themes) themes.Changed += OnSchemeSourcesChanged;
        App.TerminalSchemesChanged += OnSchemeSourcesChanged;
        Closed += (_, _) =>
        {
            if (App.Themes is { } open) open.Changed -= OnSchemeSourcesChanged;
            App.TerminalSchemesChanged -= OnSchemeSourcesChanged;
        };
    }

    private void OnSchemeSourcesChanged(object? sender, EventArgs e)
    {
        ListSchemes(SelectedScheme);
        UpdatePreview();
    }

    internal string? SelectedFamily => (FontCombo.SelectedItem as FontChoice)?.Family;

    /// <summary>The first entry of the scheme list: no scheme chosen, so new terminals take the theme's suggestion (issue #456).</summary>
    internal const string MatchTheme = "Match theme";

    /// <summary>The chosen scheme, if it isn't installed (issue #673); it is listed under <see cref="MissingLabel"/>.</summary>
    private string? _missingScheme;

    /// <summary>How <see cref="MatchTheme"/> is listed: with the scheme it gives now, such as <c>Match theme (Prism Dark)</c> (issue #681).</summary>
    internal string MatchThemeLabel { get; private set; } = MatchTheme;

    /// <summary>
    /// Fills the scheme list: <see cref="MatchTheme"/>, the built-in schemes, then the installed ones (issue #673), and
    /// selects <paramref name="chosen"/>, a scheme's name or null for <see cref="MatchTheme"/>.
    /// </summary>
    private void ListSchemes(string? chosen)
    {
        MatchThemeLabel = $"{MatchTheme} {SchemeInUse.Describe(null, App.Themes?.SuggestedTerminalScheme, App.TerminalSchemes)}";
        var schemes = new[] { MatchThemeLabel }.Concat(App.TerminalSchemes.All.Select(s => s.Name)).ToList();
        string selected;
        _missingScheme = null;
        if (string.IsNullOrWhiteSpace(chosen) || chosen == MatchTheme)
        {
            // No saved scheme is no choice: the theme's suggestion applies.
            selected = MatchThemeLabel;
        }
        else if (App.TerminalSchemes.Get(chosen) is { } known)
        {
            selected = known.Name;
        }
        else
        {
            // A scheme that isn't installed, such as one that was removed, stays chosen and is saved again as it
            // was, so it comes back once it is installed. Terminals show the default meanwhile.
            _missingScheme = chosen;
            selected = MissingLabel(chosen);
            schemes.Add(selected);
        }
        SchemeCombo.ItemsSource = schemes;
        SchemeCombo.SelectedItem = selected;
    }

    /// <summary>
    /// Opens Manage Themes at Browse → Terminal schemes (issue #676), and returns once it is closed. Tests replace it,
    /// so that no window opens.
    /// </summary>
    internal Func<Window, Task> OpenGetMore { get; set; } = owner =>
        App.Themes is null || App.InstalledSchemes is null
            ? Task.CompletedTask
            : new ManageThemesWindow(App.Themes, App.InstalledThemes, App.ChooseTheme, App.InstalledSchemes).AtBrowseSchemes().ShowDialog(owner);

    private async void GetMore_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await GetMoreAsync();

    /// <summary>Opens Manage Themes for more schemes, then lists what is installed now, keeping the choice.</summary>
    internal async Task GetMoreAsync()
    {
        await OpenGetMore(this);
        ListSchemes(SelectedScheme);
        UpdatePreview();
    }

    /// <summary>How a saved scheme that isn't installed is listed.</summary>
    internal static string MissingLabel(string name) => $"{name} (not installed)";

    /// <summary>
    /// The list's selection: <see cref="MatchTheme"/>, or the name of a scheme, built in or installed, or of a
    /// saved one that isn't installed.
    /// </summary>
    internal string SelectedScheme => SchemeCombo.SelectedItem as string is { } item
        ? item == MatchThemeLabel ? MatchTheme
        : _missingScheme is not null && item == MissingLabel(_missingScheme) ? _missingScheme : item
        : MatchTheme;

    /// <summary>
    /// What Save stores: null for <see cref="MatchTheme"/>, otherwise the scheme's name. The default scheme is
    /// stored by name too, so choosing it wins over a theme's suggestion.
    /// </summary>
    internal string? SchemeToSave => SelectedScheme == MatchTheme ? null : SelectedScheme;

    internal string SelectedCursor => CursorCombo.SelectedItem as string ?? nameof(TerminalCursorStyle.Underline);

    /// <summary>Index of <paramref name="family"/> in the font choices; the default entry for null or unknown.</summary>
    private int IndexOf(string? family)
    {
        if (string.IsNullOrWhiteSpace(family)) return 0;
        var i = _fonts.FindIndex(c => c.Family is not null && c.Family.Equals(family, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? 0 : i;
    }

    private async Task LoadInstalledAsync()
    {
        var installed = s_installedCache ??= await Task.Run(ScanInstalledMonospace).ConfigureAwait(true);

        var selected = SelectedFamily;
        foreach (var family in installed)
            if (!_fonts.Any(c => c.Family is not null && c.Family.Equals(family, StringComparison.OrdinalIgnoreCase)))
                _fonts.Add(new FontChoice($"{family} (installed)", family));

        FontCombo.ItemsSource   = _fonts.ToList();
        FontCombo.SelectedIndex = IndexOf(selected);
        InstalledStatus.Text = installed.Count == 0
            ? "No other monospace fonts found on this system."
            : $"{installed.Count} installed monospace font{(installed.Count == 1 ? "" : "s")} listed after the bundled ones.";
    }

    private void Input_Changed(object? sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void SizeBox_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e) => UpdatePreview();

    /// <summary>
    /// Redraws the preview as a small fake session in the chosen scheme: a coloured prompt, typed text in the
    /// default foreground, <c>ls</c>-style coloured output, the 16 ANSI colours, and the cursor.
    /// </summary>
    private void UpdatePreview()
    {
        if (PreviewPanel is null || SchemeCombo is null || CursorCombo is null) return; // events can fire during InitializeComponent

        var scheme = SelectedScheme == MatchTheme
            ? SessionSurfaceTemplateSelector.ResolveColorScheme(null, null, App.Themes?.SuggestedTerminalScheme)
            : App.TerminalSchemes.Find(SelectedScheme);
        var family = TerminalFonts.Resolve(SelectedFamily);
        var size   = (double)(SizeBox.Value ?? 14);
        IBrush Ansi(int i) => new SolidColorBrush(scheme.Ansi[i]);
        var fg = new SolidColorBrush(scheme.Foreground);

        PreviewBorder.Background = new SolidColorBrush(scheme.Background);
        PreviewPanel.Children.Clear();

        TextBlock Line(params Inline[] inlines)
        {
            var tb = new TextBlock { FontFamily = family, FontSize = size, Foreground = fg };
            tb.Inlines!.AddRange(inlines);
            PreviewPanel.Children.Add(tb);
            return tb;
        }
        Run R(string text, IBrush? brush = null, bool bold = false) =>
            new(text) { Foreground = brush ?? fg, FontWeight = bold ? FontWeight.Bold : FontWeight.Normal };

        Line(R("rob@destiny", Ansi(10), bold: true), R(":"), R("~/projects", Ansi(12), bold: true), R("$ "), R("ls -l"));
        Line(R("drwxr-xr-x 2 rob rob 4096 Oct 30 "), R("docs", Ansi(12), bold: true));
        Line(R("-rwxr-xr-x 1 rob rob 2290 Oct 30 "), R("build.sh", Ansi(10), bold: true));
        Line(R("-rw-r--r-- 1 rob rob 7172 Oct 30 README.md"));
        Line(R("error: ", Ansi(9), bold: true), R("warning: ", Ansi(11), bold: true), R("0O 1lI| {}[]() => != ┌─┐ ✓"));

        var cursorLine = Line(R("rob@destiny", Ansi(10), bold: true), R(":"), R("~", Ansi(12), bold: true), R("$ "));
        var cursorStyle = Enum.Parse<TerminalCursorStyle>(SelectedCursor);
        var cellWidth = size * 0.6;
        var cursor = new Rectangle
        {
            Fill = new SolidColorBrush(scheme.Cursor),
            Width  = cursorStyle == TerminalCursorStyle.Bar ? 2 : cellWidth,
            Height = cursorStyle == TerminalCursorStyle.Underline ? 2 : size * 1.2,
            VerticalAlignment = cursorStyle == TerminalCursorStyle.Underline ? VerticalAlignment.Bottom : VerticalAlignment.Center,
        };
        PreviewPanel.Children.Remove(cursorLine);
        PreviewPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { cursorLine, cursor } });

        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new(0, 8, 0, 0) };
        for (var i = 0; i < 16; i++)
            swatches.Children.Add(new Rectangle { Width = 18, Height = 10, Fill = Ansi(i), [ToolTip.TipProperty] = $"ANSI {i}" });
        PreviewPanel.Children.Add(swatches);
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        App.SetTerminalAppearance(SelectedFamily, (double)(SizeBox.Value ?? 14), SchemeToSave, SelectedCursor);
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
