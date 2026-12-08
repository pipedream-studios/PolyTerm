using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// View → Theme → Manage Themes… (issue #562): every theme there is, with switching to one, importing one from
/// a zip file and removing an installed one. Each takes effect at once.
/// </summary>
public sealed partial class ManageThemesWindow : Window
{
    private readonly ThemeManager? _themes;
    private readonly InstalledThemes? _installed;
    private readonly Action<string>? _chooseTheme;
    private List<ThemeRow> _rows = [];

    /// <summary>For the XAML loader. The window lists nothing.</summary>
    public ManageThemesWindow()
    {
        InitializeComponent();
        ImportButton.IsEnabled = false;
    }

    /// <param name="themes">The themes in the running app.</param>
    /// <param name="installed">The installed ones on disk.</param>
    /// <param name="chooseTheme">Switches to a theme, by ID, and saves the choice.</param>
    internal ManageThemesWindow(ThemeManager themes, InstalledThemes installed, Action<string> chooseTheme)
    {
        InitializeComponent();
        _themes = themes;
        _installed = installed;
        _chooseTheme = chooseTheme;
        Confirm = (title, message, action) => new ConfirmDialog(title, message, action).ShowDialog<bool>(this);

        ListThemes(this, EventArgs.Empty);
        themes.ThemesChanged += ListThemes;
        themes.Changed += MarkTheOneInUse;
        Closed += (_, _) =>
        {
            themes.ThemesChanged -= ListThemes;
            themes.Changed -= MarkTheOneInUse;
        };
    }

    /// <summary>Asks the user a yes or no question: title, message and the confirming button's text. Tests replace it.</summary>
    internal Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(false);

    private void ListThemes(object? sender, EventArgs e)
    {
        var selected = (ThemeList.SelectedItem as ThemeRow)?.Id;
        _rows = [.. _themes!.Themes.Select(theme => new ThemeRow(theme))];
        MarkTheOneInUse(sender, e);
        ThemeList.ItemsSource = _rows;
        ThemeList.SelectedItem = _rows.Find(row => row.Id == selected);
    }

    private void MarkTheOneInUse(object? sender, EventArgs e)
    {
        foreach (var row in _rows) row.InUse = row.Id == _themes!.Current.Id;
    }

    private void Use_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ThemeRow row) _chooseTheme?.Invoke(row.Id);
    }

    private async void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ThemeRow row) await RemoveAsync(row);
    }

    internal async Task RemoveAsync(ThemeRow row)
    {
        if (!await Confirm("Remove Theme", $"Remove the theme \"{row.Name}\"?", "Remove")) return;
        try
        {
            _installed!.Delete(row.Id);
        }
        catch (Exception ex)
        {
            ShowResult("error", $"\"{row.Name}\" couldn't be removed.", [ex.Message]);
            return;
        }
        // Through the app, so that the default theme is also what is saved.
        if (_themes!.Current.Id == row.Id) _chooseTheme!(BuiltInThemes.DefaultId);
        _themes.Remove(row.Id);
        ShowResult(null, $"\"{row.Name}\" was removed.", []);
    }

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        var name = "The file";
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title          = "Import Theme",
                AllowMultiple  = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Zip files") { Patterns = ["*.zip"] },
                    new FilePickerFileType("All files") { Patterns = ["*"] },
                ],
            });
            if (files.Count == 0) return;
            name = files[0].Name;
            await using var zip = await files[0].OpenReadAsync();
            await ImportAsync(zip, name);
        }
        catch (Exception ex)
        {
            ShowResult("error", $"{name} couldn't be opened.", [ex.Message]);
        }
    }

    /// <summary>Checks the theme in a zip file and installs it, without switching to it.</summary>
    internal async Task ImportAsync(Stream zip, string fileName)
    {
        var package = _installed!.ReadZip(zip, fileName);
        if (package.Theme is not { } theme)
        {
            ShowResult("error", $"{fileName} wasn't imported.", package.Problems);
            return;
        }
        if (_installed.Contains(theme.Id)
            && !await Confirm("Replace Theme", $"A theme with the ID \"{theme.Id}\" is already installed. Replace it with \"{theme.Name}\" from {fileName}?", "Replace"))
            return;

        try
        {
            _installed.Install(package);
        }
        catch (Exception ex)
        {
            ShowResult("error", $"\"{theme.Name}\" couldn't be installed.", [ex.Message]);
            return;
        }
        _themes!.Add(theme);

        var row = _rows.Find(r => r.Id == theme.Id);
        ThemeList.SelectedItem = row;
        if (row is not null) ThemeList.ScrollIntoView(row);
        if (package.Problems.Count == 0) ShowResult(null, $"\"{theme.Name}\" was installed.", []);
        else ShowResult("warning", $"\"{theme.Name}\" was installed, but not everything in it can be used:", package.Problems);
    }

    /// <param name="kind">The panel's style class: <c>warning</c>, <c>error</c>, or null when all went well.</param>
    private void ShowResult(string? kind, string title, IReadOnlyList<string> details)
    {
        ResultPanel.Classes.Set("warning", kind == "warning");
        ResultPanel.Classes.Set("error", kind == "error");
        ResultTitle.Text = title;
        ResultDetails.Text = string.Join(Environment.NewLine, details);
        ResultDetails.IsVisible = details.Count > 0;
        ResultPanel.IsVisible = true;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}

/// <summary>A theme in the Manage Themes list.</summary>
internal sealed partial class ThemeRow(ThemeDefinition theme) : ObservableObject
{
    public string Id => theme.Id;

    public string Name => theme.Name;

    public string? Description => theme.Description;

    /// <summary>Only installed themes can be removed.</summary>
    public bool CanRemove { get; } = !BuiltInThemes.Ids.Contains(theme.Id);

    /// <summary>Where it comes from, its variants, and what it says about its author and licence.</summary>
    public string Details => string.Join(" · ", new[]
    {
        CanRemove ? "Installed" : "Built-in",
        theme.HasBothVariants ? "Dark and Light" : theme.Dark is not null ? "Dark" : "Light",
        theme.Author is { } author ? $"by {author}" : null,
        theme.License,
    }.OfType<string>());

    // For screen readers, which would otherwise say the same for every row's buttons.
    public string UseLabel => $"Use {Name}";

    public string RemoveLabel => $"Remove {Name}";

    [ObservableProperty]
    private bool _inUse;
}
