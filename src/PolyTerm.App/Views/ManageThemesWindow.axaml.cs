using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// View → Theme → Manage Themes… (issue #562): every theme there is, with switching to one, importing one from
/// a zip file and removing an installed one. Its Browse tab installs and updates themes from the themes
/// repository (issue #564). Each takes effect at once.
/// </summary>
public sealed partial class ManageThemesWindow : Window
{
    private readonly ThemeManager? _themes;
    private readonly InstalledThemes? _installed;
    private readonly Action<string>? _chooseTheme;
    private List<ThemeRow> _rows = [];
    private List<BrowseRow> _browseRows = [];
    private bool _browsed;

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
        ShowLicenseText = (title, text) => new LicenseWindow(title, text).ShowDialog(this);

        ListThemes(this, EventArgs.Empty);
        themes.ThemesChanged += ListThemes;
        themes.Changed += MarkTheOneInUse;
        Closed += (_, _) =>
        {
            themes.ThemesChanged -= ListThemes;
            themes.Changed -= MarkTheOneInUse;
            ReleaseBrowsePictures();
        };
    }

    /// <summary>Whether a font family is installed here, for the font samples. Tests replace it.</summary>
    internal Func<string, bool> IsFontInstalled { get; set; } = InterfaceFont.IsInstalled;

    /// <summary>Gets the themes repository's zip. Tests replace it, so that they don't use the network.</summary>
    internal Func<CancellationToken, Task<byte[]>> Download { get; set; } = cancel => ThemeRepository.DownloadAsync(cancel);

    /// <summary>Asks the user a yes or no question: title, message and the confirming button's text. Tests replace it.</summary>
    internal Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(false);

    private void ListThemes(object? sender, EventArgs e)
    {
        var selected = (ThemeList.SelectedItem as ThemeRow)?.Id;
        _rows = [.. _themes!.Themes.Select(theme => new ThemeRow(theme, _installed!.HasLicense(theme.Id), _installed.BaseColors, IsFontInstalled))];
        MarkTheOneInUse(sender, e);
        ThemeList.ItemsSource = _rows;
        ThemeList.SelectedItem = _rows.Find(row => row.Id == selected);
    }

    private void MarkTheOneInUse(object? sender, EventArgs e)
    {
        foreach (var row in _rows) row.InUse = row.Id == _themes!.Current.Id;
        MarkWhatIsInstalled();
    }

    private void Use_Click(object? sender, RoutedEventArgs e)
    {
        var id = (sender as Control)?.DataContext switch
        {
            ThemeRow row  => row.Id,
            BrowseRow row => row.Id,
            _             => null,
        };
        if (id is not null) _chooseTheme?.Invoke(id);
    }

    /// <summary>Shows a licence text: the window's title and the text. Tests replace it, so that no window opens.</summary>
    internal Func<string, string, Task> ShowLicenseText { get; set; } = (_, _) => Task.CompletedTask;

    private async void License_Click(object? sender, RoutedEventArgs e)
    {
        switch ((sender as Control)?.DataContext)
        {
            case ThemeRow row: await ShowLicenseAsync(row.Name, _installed!.ReadLicense(row.Id)); break;
            case BrowseRow row: await ShowLicenseAsync(row.Name, (row.Package.LicenseText, null)); break;
        }
    }

    /// <summary>Opens a theme's licence text, or says why it can't be shown (issue #576).</summary>
    internal async Task ShowLicenseAsync(string themeName, (string? Text, string? Problem) license)
    {
        if (license.Text is { } text)
            await ShowLicenseText($"Licence of {themeName}", text);
        else
            ShowResult("error", $"The licence of \"{themeName}\" can't be shown.", [license.Problem ?? "It has no licence file."]);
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

        // From the Browse tab too: an imported theme is only sure to be in the other one's list.
        if (Install(package, theme, "installed")) Tabs.SelectedIndex = 0;
    }

    /// <summary>Installs a theme that was accepted, without switching to it, and says how it went.</summary>
    private bool Install(ThemePackage package, ThemeDefinition theme, string done)
    {
        try
        {
            _installed!.Install(package);
        }
        catch (Exception ex)
        {
            ShowResult("error", $"\"{theme.Name}\" couldn't be {done}.", [ex.Message]);
            return false;
        }
        _themes!.Add(theme);

        var row = _rows.Find(r => r.Id == theme.Id);
        ThemeList.SelectedItem = row;
        if (row is not null) ThemeList.ScrollIntoView(row);

        var problems = package.Problems;
        // An SVG file is only read when its set is used, so this is where its author is told about a bad one (issue #574).
        // It isn't done for the Browse list, which would read every theme's files. What is read is kept for the first use.
        if (theme.Icons?.ReadSvgs() is { } why)
            problems = [.. problems, $"Icon set {theme.Icons.Id} can't be used, so the {IconLibrary.DefaultSetId} icons are used instead: {why}"];
        if (problems.Count == 0) ShowResult(null, $"\"{theme.Name}\" was {done}.", []);
        else ShowResult("warning", $"\"{theme.Name}\" was {done}, but not everything in it can be used:", problems);
        return true;
    }

    private async void Tabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // The lists' own selections bubble up to here too.
        if (ReferenceEquals(e.Source, Tabs) && BrowseTab is { IsSelected: true } && !_browsed) await BrowseAsync();
    }

    private async void TryAgain_Click(object? sender, RoutedEventArgs e) => await BrowseAsync();

    /// <summary>
    /// Downloads the themes repository and lists what is in it (issue #564). The list is kept until the window
    /// closes, and a download that failed is only tried again when the user asks.
    /// </summary>
    internal async Task BrowseAsync()
    {
        if (_installed is null) return;
        _browsed = true;
        ShowBrowse(LoadingPanel);
        using var closed = new CancellationTokenSource();
        void Stop(object? sender, EventArgs e) => closed.Cancel();
        Closed += Stop;
        try
        {
            var zip = await Download(closed.Token);
            if (closed.IsCancellationRequested) return;
            var packages = _installed.ReadRepository(zip);

            _browseRows =
            [
                .. packages.Where(package => package.Theme is not null)
                    .Select(package => new BrowseRow(package, package.Theme!, _installed.BaseColors, IsFontInstalled))
                    .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
            MarkWhatIsInstalled();
            BrowseList.ItemsSource = _browseRows;

            var leftOut = packages.Count - _browseRows.Count;
            LeftOutText.Text = leftOut == 1
                ? "1 theme isn't listed, because this version of PolyTerm can't use it."
                : $"{leftOut} themes aren't listed, because this version of PolyTerm can't use them.";
            LeftOutText.IsVisible = leftOut > 0;
            ShowBrowse(BrowseList);
        }
        catch (Exception ex)
        {
            if (closed.IsCancellationRequested) return;
            FailedText.Text = ex is InvalidDataException ? $"The download can't be used: {ex.Message}." : ex.Message;
            ShowBrowse(FailedPanel);
        }
        finally
        {
            Closed -= Stop;
        }
    }

    /// <summary>
    /// Lets go of the pictures the Browse samples decoded (issue #629). Those themes' icon sets are only here for the
    /// list, so nothing else holds them; a built-in set is the one in use, and is left alone.
    /// </summary>
    private void ReleaseBrowsePictures()
    {
        foreach (var set in _browseRows.Select(row => row.Theme.Icons).OfType<IconSet>())
        {
            if (IconLibrary.BuiltIn.Values.Contains(set)) continue;
            foreach (var image in set.Icons.Values.Select(icon => icon.Image).OfType<IconImage>())
            {
                image.Dark.Dispose();
                image.Light.Dispose();
            }
        }
    }

    private void ShowBrowse(Control shown)
    {
        foreach (var control in new Control[] { LoadingPanel, FailedPanel, BrowseList }) control.IsVisible = control == shown;
    }

    private void MarkWhatIsInstalled()
    {
        foreach (var row in _browseRows)
        {
            var loaded = _themes!.Themes.Any(theme => theme.Id == row.Id);
            var same = _installed!.Matches(row.Package);
            row.CanUpdate = !same && _installed.Contains(row.Id);
            // Also for files that were put there by hand since PolyTerm started, which it hasn't loaded.
            row.CanInstall = !row.CanUpdate && !(same && loaded);
            row.InUse = !row.CanInstall && loaded && _themes.Current.Id == row.Id;
            row.CanUse = !row.CanInstall && loaded && !row.InUse;
        }
    }

    private async void Install_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is BrowseRow row) await InstallAsync(row);
    }

    /// <summary>Installs a theme from the repository, or updates the installed one after asking.</summary>
    internal async Task InstallAsync(BrowseRow row)
    {
        // Compared again, in case the files have changed since they were listed.
        var replaces = _installed!.Contains(row.Id) && !_installed.Matches(row.Package);
        if (replaces && !await Confirm("Update Theme",
                $"Replace the installed \"{row.Name}\" with the copy in the themes repository? Any changes made to the installed copy will be lost.",
                "Update"))
            return;
        Install(row.Package, row.Theme, replaces ? "updated" : "installed");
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
internal sealed partial class ThemeRow(
    ThemeDefinition theme, bool hasLicense = false, ThemeBase? baseColors = null, Func<string, bool>? isInstalled = null) : ObservableObject
{
    /// <summary>The theme's icons and font on each variant's colours (issue #629); none for a row made without the base colours.</summary>
    public IReadOnlyList<VariantPreview> Previews { get; } =
        baseColors is null ? [] : VariantPreview.Of(theme, baseColors, isInstalled ?? InterfaceFont.IsInstalled);

    public string Id => theme.Id;

    public string Name => theme.Name;

    public string? Description => theme.Description;

    /// <summary>It has a <c>LICENSE.txt</c> (issue #576). Built-in themes have none.</summary>
    public bool HasLicense => hasLicense;

    public string LicenseLabel => $"Licence of {Name}";

    /// <summary>Only installed themes can be removed.</summary>
    public bool CanRemove { get; } = !BuiltInThemes.Ids.Contains(theme.Id);

    /// <summary>Where it comes from, its variants, and what it says about its author and licence.</summary>
    public string Details => DetailsOf(theme, CanRemove ? "Installed" : "Built-in");

    internal static string DetailsOf(ThemeDefinition theme, string? origin) => string.Join(" · ", new[]
    {
        origin,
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

/// <summary>A theme in the themes repository, in the Browse list (issue #564).</summary>
internal sealed partial class BrowseRow(
    ThemePackage package, ThemeDefinition theme, ThemeBase baseColors, Func<string, bool> isInstalled) : ObservableObject
{
    public ThemePackage Package => package;

    public ThemeDefinition Theme => theme;

    public string Id => theme.Id;

    public string Name => theme.Name;

    public string? Description => theme.Description;

    public string Details => ThemeRow.DetailsOf(theme, null);

    /// <summary>The repository's copy has a licence text that can be shown (issue #576).</summary>
    public bool HasLicense => package.LicenseText is not null;

    public string LicenseLabel => $"Licence of {Name}";

    /// <summary>One strip of colours, with the theme's icons and font on them, for each variant the theme has.</summary>
    public IReadOnlyList<VariantPreview> Previews { get; } = VariantPreview.Of(theme, baseColors, isInstalled);

    public string InstallLabel => $"Install {Name}";

    public string UpdateLabel => $"Update {Name}";

    public string UseLabel => $"Use {Name}";

    [ObservableProperty]
    private bool _canInstall;

    /// <summary>It is installed, but its files differ from the repository's.</summary>
    [ObservableProperty]
    private bool _canUpdate;

    [ObservableProperty]
    private bool _canUse;

    [ObservableProperty]
    private bool _inUse;
}

/// <summary>
/// A variant's main colours, as they look (what the theme leaves out is the base's, and nothing is see-through), and
/// <see cref="Sample"/>, its icons and font on those colours (issue #629).
/// </summary>
internal sealed record VariantPreview(string Label, IReadOnlyList<IBrush> Colours, ThemeSample Sample)
{
    private static readonly string[] s_shown =
        [ThemeBase.WindowBackground, ThemeBase.ChromeBackground, ThemeBase.Divider, ThemeBase.Accent, ThemeBase.TextMuted];

    /// <summary>One preview for each variant <paramref name="theme"/> has, Dark first.</summary>
    public static IReadOnlyList<VariantPreview> Of(ThemeDefinition theme, ThemeBase baseColors, Func<string, bool> isInstalled) =>
    [
        .. new[] { (Variant: theme.Dark, Dark: true), (Variant: theme.Light, Dark: false) }
            .Where(v => v.Variant is not null)
            .Select(v => Of(theme, v.Variant!, v.Dark, baseColors, isInstalled)),
    ];

    public static VariantPreview Of(
        ThemeDefinition theme, ThemeVariantDefinition variant, bool dark, ThemeBase baseColors, Func<string, bool> isInstalled)
    {
        var window = ColorContrast.Over(ColourOf(ThemeBase.WindowBackground), baseColors.Window(dark));
        return new VariantPreview(dark ? "Dark" : "Light",
            [.. s_shown.Select(name => new ImmutableSolidColorBrush(
                name == ThemeBase.WindowBackground ? window : ColorContrast.Over(ColourOf(name), window)))],
            ThemePreview.Describe(theme, variant, dark, window, baseColors, isInstalled));

        Color ColourOf(string name) =>
            variant.Overrides.TryGetValue(name, out var own) ? own : baseColors.Get(name, dark) ?? baseColors.Window(dark);
    }
}
