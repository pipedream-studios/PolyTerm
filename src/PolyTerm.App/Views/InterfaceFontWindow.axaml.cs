using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// View → Theme → Interface Font… (issue #528): the user's own UI font and size, each "Match theme" by default,
/// like the colour scheme in Terminal Appearance. Save stores and applies them.
/// </summary>
public sealed partial class InterfaceFontWindow : Window
{
    /// <summary>One entry in a list: <see cref="Family"/> or <see cref="Size"/> null is "Match theme".</summary>
    internal sealed record Choice(string Label, string? Family = null, double? Size = null)
    {
        public override string ToString() => Label;
    }

    private readonly ThemeFont? _themeFont;
    private readonly Action<string?, double?> _save;
    private readonly HashSet<string> _installed;

    /// <summary>For the XAML previewer and loader only.</summary>
    public InterfaceFontWindow() : this(null, null, null, [], (_, _) => { })
    {
    }

    /// <param name="themeFont">The theme in use's font, for what "Match theme" means.</param>
    /// <param name="family">The user's saved family, or null for "Match theme".</param>
    /// <param name="size">The user's saved size, or null for "Match theme".</param>
    /// <param name="installed">The installed font families, sorted.</param>
    /// <param name="save">Stores and applies a choice.</param>
    internal InterfaceFontWindow(ThemeFont? themeFont, string? family, double? size, IReadOnlyList<string> installed,
        Action<string?, double?> save)
    {
        InitializeComponent();
        _themeFont = themeFont;
        _save = save;
        _installed = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);

        // A note under the list says when the theme's font isn't installed here: in the list itself it was cut off.
        var themeFamily = themeFont?.Family ?? InterfaceFont.DefaultFamily;
        if (Usable(themeFamily) is null)
        {
            ThemeFontNote.Text = $"The theme's font, {themeFamily}, isn't installed, so \"Match theme\" uses {InterfaceFont.DefaultFamily}.";
            ThemeFontNote.IsVisible = true;
        }
        var families = new List<Choice>
        {
            new($"Match theme ({themeFamily})"),
            new($"{InterfaceFont.DefaultFamily} (built in)", InterfaceFont.DefaultFamily),
        };
        var saved = family is { Length: > 0 } && !Same(family, InterfaceFont.DefaultFamily)
            // A saved font that has since gone stays selected, so that Save doesn't change it unasked.
            ? (installed.FirstOrDefault(n => Same(n, family)) is { } name
                ? new Choice(name, name)
                : new Choice($"{family} (not installed)", family))
            : null;
        if (saved is not null) families.Add(saved);
        FamilyCombo.ItemsSource = families;
        FamilyCombo.SelectedItem = families.FirstOrDefault(c => Same(c.Family, family)) ?? families[0];

        // The window opens with the choices above, and the other installed fonts are added once it is up: a list
        // of a few hundred took about half a second to set up on the Linux test VM, the most of opening the window.
        Dispatcher.UIThread.Post(() =>
        {
            var selected = FamilyCombo.SelectedItem;
            var all = families.Where(c => c != saved).ToList();
            all.AddRange(installed
                .Where(name => !Same(name, InterfaceFont.DefaultFamily))
                .Select(name => saved is not null && Same(name, saved.Family) ? saved : new Choice(name, name)));
            if (saved is not null && !all.Contains(saved)) all.Add(saved);
            FamilyCombo.ItemsSource = all;
            FamilyCombo.SelectedItem = selected;
        }, DispatcherPriority.Background);

        var sizes = new List<Choice> { new($"Match theme ({Format(themeFont?.Size ?? InterfaceFont.DefaultSize)})") };
        for (var s = InterfaceFont.MinSize; s <= InterfaceFont.MaxSize; s++)
            sizes.Add(new Choice(Format(s), Size: s));
        // A size the theme or a hand-edited file gave that isn't a whole number still shows.
        if (InterfaceFont.IsUsableSize(size) && !sizes.Any(c => c.Size == size))
            sizes.Add(new Choice(Format(size!.Value), Size: size));
        SizeCombo.ItemsSource = sizes;
        SizeCombo.SelectedItem = sizes.FirstOrDefault(c => c.Size is not null && c.Size == size) ?? sizes[0];

        UpdatePreview();
    }

    /// <summary>The family Save stores: null for "Match theme".</summary>
    internal string? SelectedFamily => (FamilyCombo.SelectedItem as Choice)?.Family;

    /// <summary>The size Save stores: null for "Match theme".</summary>
    internal double? SelectedSize => (SizeCombo.SelectedItem as Choice)?.Size;

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static string Format(double size) => size.ToString("0.#", CultureInfo.CurrentCulture);

    private void Input_Changed(object? sender, SelectionChangedEventArgs e) => UpdatePreview();

    /// <summary><paramref name="family"/> if it can be drawn here (Inter or an installed font), else null.</summary>
    private string? Usable(string? family) =>
        family is null ? null
        : family.Equals(InterfaceFont.DefaultFamily, StringComparison.OrdinalIgnoreCase) ? InterfaceFont.DefaultFamily
        : _installed.Contains(family) ? family
        : null;

    /// <summary>
    /// The family the preview is drawn in: the font the app would use with this choice, falling back as
    /// <see cref="InterfaceFont.Apply"/> does. A missing font is never asked for: on the Linux test VM Avalonia
    /// then drew the preview in another installed font, which isn't what the app would use.
    /// </summary>
    internal string PreviewFamily =>
        Usable(SelectedFamily) ?? Usable(_themeFont?.Family) ?? InterfaceFont.DefaultFamily;

    private void UpdatePreview()
    {
        if (Preview is null || FamilyCombo is null || SizeCombo is null) return; // events can fire during InitializeComponent
        Preview.FontFamily = InterfaceFont.FontFamilyFor(PreviewFamily);
        Preview.FontSize = SelectedSize ?? _themeFont?.Size ?? InterfaceFont.DefaultSize;
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        _save(SelectedFamily, SelectedSize);
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
