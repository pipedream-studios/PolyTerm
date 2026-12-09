using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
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

        var families = new List<Choice>
        {
            new($"Match theme ({themeFont?.Family ?? InterfaceFont.DefaultFamily})"),
            new($"{InterfaceFont.DefaultFamily} (built in)", InterfaceFont.DefaultFamily),
        };
        families.AddRange(installed
            .Where(name => !name.Equals(InterfaceFont.DefaultFamily, StringComparison.OrdinalIgnoreCase))
            .Select(name => new Choice(name, name)));
        // A saved font that has since gone stays selected, so that Save doesn't change it unasked.
        if (family is { Length: > 0 } && !families.Any(c => Same(c.Family, family)))
            families.Add(new Choice($"{family} (not installed)", family));
        FamilyCombo.ItemsSource = families;
        FamilyCombo.SelectedItem = families.FirstOrDefault(c => Same(c.Family, family)) ?? families[0];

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

    private void UpdatePreview()
    {
        if (Preview is null || FamilyCombo is null || SizeCombo is null) return; // events can fire during InitializeComponent
        Preview.FontFamily = InterfaceFont.FontFamilyFor(SelectedFamily ?? _themeFont?.Family ?? InterfaceFont.DefaultFamily);
        Preview.FontSize = SelectedSize ?? _themeFont?.Size ?? InterfaceFont.DefaultSize;
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        _save(SelectedFamily, SelectedSize);
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
