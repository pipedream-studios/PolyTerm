using System.Diagnostics.CodeAnalysis;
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
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "A CancellationTokenSource that never had a timer or wait handle, and a SemaphoreSlim whose AvailableWaitHandle isn't read, hold nothing to dispose; the window closes them by being collected.")]
public sealed partial class ManageThemesWindow : Window
{
    private readonly ThemeManager? _themes;
    private readonly InstalledThemes? _installed;
    private readonly Action<string>? _chooseTheme;
    private List<ThemeRow> _rows = [];
    private List<BrowseRow> _browseRows = [];
    private bool _browsed;
    private ThemeIndex? _index;

    // Stops what is downloading when the window closes. Every download for the Browse tab is for as long as the window is open.
    private readonly CancellationTokenSource _closed = new();

    // So that a long list of themes with icons of their own doesn't open a long list of connections at once.
    private readonly SemaphoreSlim _downloads = new(3);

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

        BrowseList.ContainerPrepared += BrowseList_ContainerPrepared;

        ListThemes(this, EventArgs.Empty);
        themes.ThemesChanged += ListThemes;
        themes.Changed += MarkTheOneInUse;
        App.TerminalSchemesChanged += ShowSchemeNotices;
        Closed += (_, _) =>
        {
            themes.ThemesChanged -= ListThemes;
            themes.Changed -= MarkTheOneInUse;
            App.TerminalSchemesChanged -= ShowSchemeNotices;
            _closed.Cancel();
            ReleaseBrowsePictures();
        };
    }

    /// <summary>Whether a font family is installed here, for the font samples. Tests replace it.</summary>
    internal Func<string, bool> IsFontInstalled { get; set; } = InterfaceFont.IsInstalled;

    /// <summary>Gets the themes repository's index (issue #628). Tests replace it, so that they don't use the network.</summary>
    internal Func<CancellationToken, Task<ThemeIndex>> GetIndex { get; set; } = cancel => ThemeRepository.GetIndexAsync(cancel);

    /// <summary>Gets the zip of a theme in the index, checked against the index. Tests replace it.</summary>
    internal Func<ThemeIndex, IndexTheme, CancellationToken, Task<byte[]>> GetZip { get; set; } =
        (index, theme, cancel) => ThemeRepository.GetZipAsync(index, theme, cancel);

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

    /// <summary>A scheme was installed or removed (issue #674): the notices about missing schemes are read again.</summary>
    private void ShowSchemeNotices(object? sender, EventArgs e)
    {
        foreach (var row in _rows) row.RefreshSchemeNotice();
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
            case BrowseRow row: await ShowLicenseAsync(row); break;
        }
    }

    /// <summary>Opens the licence of a theme in the repository, whose zip is downloaded first if it isn't here yet.</summary>
    internal async Task ShowLicenseAsync(BrowseRow row)
    {
        ThemePackage package;
        row.Busy = true;
        try
        {
            package = await PackageOf(row);
        }
        catch (Exception ex) when (ex is ThemeDownloadException or InvalidDataException)
        {
            ShowResult("error", $"The licence of \"{row.Name}\" can't be shown.", [ex.Message]);
            return;
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            row.Busy = false;
        }
        await ShowLicenseAsync(row.Name, (package.LicenseText, package.LicenseText is null ? "It has a licence file that can't be shown." : null));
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
    /// Downloads the themes repository's index and lists what is in it (issues #564 and #628). Only the index is
    /// downloaded for the list: a theme's zip comes when it is installed or its icons are drawn. The list is kept
    /// until the window closes, and a download that failed is only tried again when the user asks.
    /// </summary>
    internal async Task BrowseAsync()
    {
        if (_installed is null) return;
        _browsed = true;
        ShowBrowse(LoadingPanel);
        try
        {
            var index = await GetIndex(_closed.Token);
            if (_closed.IsCancellationRequested) return;
            if (index.Themes.Count == 0) throw new InvalidDataException("it has no themes");
            _index = index;

            _browseRows =
            [
                .. index.Themes
                    .Select(entry => (Entry: entry, Theme: _installed.ReadListed(entry)))
                    .Where(listed => listed.Theme is not null)
                    .Select(listed => new BrowseRow(listed.Entry, listed.Theme!, _installed.BaseColors, IsFontInstalled))
                    .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
            MarkWhatIsInstalled();
            BrowseList.ItemsSource = _browseRows;

            var leftOut = index.Themes.Count - _browseRows.Count;
            LeftOutText.Text = leftOut == 1
                ? "1 theme isn't listed, because this version of PolyTerm can't use it."
                : $"{leftOut} themes aren't listed, because this version of PolyTerm can't use them.";
            LeftOutText.IsVisible = leftOut > 0;
            ShowBrowse(BrowseList);
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            FailedText.Text = ex is InvalidDataException ? $"The download can't be used: {ex.Message}." : ex.Message;
            ShowBrowse(FailedPanel);
        }
    }

    /// <summary>A row of the list has been drawn for the first time: its theme's own icons need its zip, which is downloaded now (issue #628).</summary>
    private void BrowseList_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        // A row whose download failed isn't tried again every time it scrolls into view: installing it is what tries again.
        if (e.Container.DataContext is BrowseRow { Entry.OwnIcons: true, Package: null, Loading: null or { IsFaulted: false } } row) _ = LoadIconsAsync(row);
    }

    /// <summary>
    /// Downloads the zip of a theme with icons of its own, so that the list can show them (issue #629). The row keeps
    /// the default icons if it fails, and says why when the theme is installed.
    /// </summary>
    internal async Task LoadIconsAsync(BrowseRow row)
    {
        try
        {
            await PackageOf(row);
        }
        catch (Exception ex) when (ex is ThemeDownloadException or InvalidDataException or OperationCanceledException)
        {
            // Nothing to say here: the user didn't ask for the theme.
        }
    }

    /// <summary>
    /// The files of a theme in the repository, downloaded and checked, once for each row: a second asker, such as an
    /// install while the icons are on their way, waits for the first. A failed download is tried again by the next.
    /// </summary>
    /// <exception cref="ThemeDownloadException">It couldn't be downloaded, or can't be used.</exception>
    internal Task<ThemePackage> PackageOf(BrowseRow row)
    {
        if (row.Package is { } have) return Task.FromResult(have);
        if (row.Loading is { IsFaulted: false, IsCanceled: false } running) return running;
        return row.Loading = LoadPackageAsync(row);
    }

    private async Task<ThemePackage> LoadPackageAsync(BrowseRow row)
    {
        var cancel = _closed.Token;
        byte[] zip;
        await _downloads.WaitAsync(cancel);
        try
        {
            zip = await GetZip(_index!, row.Entry, cancel);
        }
        finally
        {
            _downloads.Release();
        }
        cancel.ThrowIfCancellationRequested();

        using var stream = new MemoryStream(zip, writable: false);
        var package = _installed!.ReadZip(stream, row.Entry.Zip.Name);
        if (package.Theme is not { } theme || theme.Id != row.Entry.Id)
            throw new ThemeDownloadException($"\"{row.Name}\" can't be used: {(package.Problems.Count > 0 ? string.Join(" ", package.Problems) : "its files aren't the ones the index describes")}");
        row.SetPackage(package);
        return package;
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
            var same = _installed!.Matches(row.Entry);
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
        var replaces = _installed!.Contains(row.Id) && !_installed.Matches(row.Entry);
        if (replaces && !await Confirm("Update Theme",
                $"Replace the installed \"{row.Name}\" with the copy in the themes repository? Any changes made to the installed copy will be lost.",
                "Update"))
            return;

        ThemePackage package;
        row.Busy = true;
        try
        {
            package = await PackageOf(row);
        }
        catch (Exception ex) when (ex is ThemeDownloadException or InvalidDataException)
        {
            ShowResult("error", $"\"{row.Name}\" couldn't be downloaded.", [ex.Message]);
            return;
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            row.Busy = false;
        }
        Install(package, row.Theme, replaces ? "updated" : "installed");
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
/// <param name="schemeExists">Whether a terminal scheme is installed or built in; <see cref="App.TerminalSchemes"/> looks it up if null.</param>
internal sealed partial class ThemeRow(
    ThemeDefinition theme, bool hasLicense = false, ThemeBase? baseColors = null, Func<string, bool>? isInstalled = null,
    Func<string, bool>? schemeExists = null) : ObservableObject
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

    /// <summary>
    /// Says which of the theme's suggested terminal schemes aren't installed (issue #674), or null if all are, or it
    /// suggests none. A zip holds only the theme, so this is what shows after Import from Zip….
    /// </summary>
    public string? SchemeNotice => SchemeNoticeOf(theme, schemeExists ?? (name => App.TerminalSchemes.Exists(name)));

    /// <summary>Tells the list that schemes were installed or removed, so that <see cref="SchemeNotice"/> is read again.</summary>
    public void RefreshSchemeNotice()
    {
        OnPropertyChanged(nameof(SchemeNotice));
        OnPropertyChanged(nameof(AccessibleName));
    }

    /// <summary>The schemes the variants suggest that <paramref name="exists"/> says aren't there, each named once (Dark's first).</summary>
    internal static string? SchemeNoticeOf(ThemeDefinition theme, Func<string, bool> exists)
    {
        var missing = new[] { theme.Dark?.SuggestedTerminalScheme, theme.Light?.SuggestedTerminalScheme }
            .OfType<string>()
            .Where(name => !exists(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => $"\"{name}\"")
            .ToList();
        return missing.Count switch
        {
            0 => null,
            1 => $"Terminal scheme {missing[0]} isn't installed; terminals use the default until it is.",
            _ => $"Terminal schemes {string.Join(" and ", missing)} aren't installed; terminals use the default until they are.",
        };
    }

    /// <summary>Screen-reader name for this row in the Installed themes list (issue #660).</summary>
    public string AccessibleName
    {
        get
        {
            var parts = new List<string>(4) { Name };
            if (!string.IsNullOrWhiteSpace(Details)) parts.Add(Details);
            if (InUse) parts.Add("In use");
            if (SchemeNotice is { } notice) parts.Add(notice);
            return string.Join(", ", parts);
        }
    }

    public override string ToString() => AccessibleName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _inUse;
}

/// <summary>A theme in the themes repository, in the Browse list (issues #564 and #628).</summary>
internal sealed partial class BrowseRow : ObservableObject
{
    private readonly ThemeBase _baseColors;
    private readonly Func<string, bool> _isInstalled;

    /// <param name="entry">The theme in the repository's index.</param>
    /// <param name="theme">The theme as <c>theme.json</c> alone gives it: with the default icons if it has some of its own.</param>
    public BrowseRow(IndexTheme entry, ThemeDefinition theme, ThemeBase baseColors, Func<string, bool> isInstalled)
    {
        Entry = entry;
        Theme = theme;
        _baseColors = baseColors;
        _isInstalled = isInstalled;
        _previews = VariantPreview.Of(theme, baseColors, isInstalled);
    }

    /// <summary>What the index says about the theme: its files and hashes.</summary>
    public IndexTheme Entry { get; }

    /// <summary>The theme's files, once its zip has been downloaded and checked, or null.</summary>
    public ThemePackage? Package { get; private set; }

    /// <summary>The download of <see cref="Package"/> that is under way or failed, so that one is shared.</summary>
    internal Task<ThemePackage>? Loading { get; set; }

    /// <summary>The theme, with its own icons once <see cref="Package"/> is here.</summary>
    public ThemeDefinition Theme { get; private set; }

    public string Id => Entry.Id;

    public string Name => Theme.Name;

    public string? Description => Theme.Description;

    public string Details => ThemeRow.DetailsOf(Theme, null);

    /// <summary>The repository's copy has a licence file (issue #576). Its text is downloaded with the theme when it is asked for.</summary>
    public bool HasLicense => Entry.Files.Any(file => file.Name == ThemeLicense.FileName);

    public string LicenseLabel => $"Licence of {Name}";

    /// <summary>One strip of colours, with the theme's icons and font on them, for each variant the theme has.</summary>
    [ObservableProperty]
    private IReadOnlyList<VariantPreview> _previews;

    public string InstallLabel => $"Install {Name}";

    public string UpdateLabel => $"Update {Name}";

    public string UseLabel => $"Use {Name}";

    /// <summary>The theme's zip has been downloaded, and the same row's buttons wait for it.</summary>
    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    private bool _canInstall;

    /// <summary>It is installed, but its files differ from the repository's.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _canUpdate;

    [ObservableProperty]
    private bool _canUse;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _inUse;

    /// <summary>Screen-reader name for this row in the Browse themes list (issue #660).</summary>
    public string AccessibleName
    {
        get
        {
            var parts = new List<string>(3) { Name };
            if (!string.IsNullOrWhiteSpace(Details)) parts.Add(Details);
            if (InUse) parts.Add("In use");
            else if (CanUpdate) parts.Add("Update available");
            return string.Join(", ", parts);
        }
    }

    public override string ToString() => AccessibleName;

    /// <summary>Takes in the downloaded files: the theme now has its own icons, which the preview draws.</summary>
    public void SetPackage(ThemePackage package)
    {
        Package = package;
        Theme = package.Theme!;
        Previews = VariantPreview.Of(Theme, _baseColors, _isInstalled);
        OnPropertyChanged(nameof(AccessibleName));
    }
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
