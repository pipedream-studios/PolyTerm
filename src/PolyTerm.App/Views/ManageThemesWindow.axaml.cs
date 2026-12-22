using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;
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

    // Terminal schemes (issue #676).
    private readonly InstalledSchemes? _schemes;
    private List<SchemeRow> _schemeRows = [];
    private List<BrowseSchemeRow> _browseSchemeRows = [];
    private bool _showSchemes;
    private bool _browseListed;
    private string? _leftOutThemes;
    private string? _leftOutSchemes;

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
    /// <param name="schemes">The installed terminal schemes on disk (issue #676), or null for none to manage.</param>
    internal ManageThemesWindow(ThemeManager themes, InstalledThemes installed, Action<string> chooseTheme, InstalledSchemes? schemes = null)
    {
        InitializeComponent();
        _themes = themes;
        _installed = installed;
        _chooseTheme = chooseTheme;
        _schemes = schemes;
        InstalledSchemesSwitch.IsEnabled = BrowseSchemesSwitch.IsEnabled = schemes is not null;
        ListSchemes();
        Confirm = (title, message, action) => new ConfirmDialog(title, message, action).ShowDialog<bool>(this);
        ShowLicenseText = (title, text) => new LicenseWindow(title, text).ShowDialog(this);

        BrowseList.ContainerPrepared += BrowseList_ContainerPrepared;

        ListThemes(this, EventArgs.Empty);
        themes.ThemesChanged += ListThemes;
        themes.Changed += MarkTheOneInUse;
        App.TerminalSchemesChanged += ShowSchemeNotices;
        // A scheme chosen in Terminal Appearance while this is open moves the In use mark (issue #681).
        App.TerminalAppearanceChanged += OnTerminalAppearanceChanged;
        Closed += (_, _) =>
        {
            themes.ThemesChanged -= ListThemes;
            themes.Changed -= MarkTheOneInUse;
            App.TerminalSchemesChanged -= ShowSchemeNotices;
            App.TerminalAppearanceChanged -= OnTerminalAppearanceChanged;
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

    /// <summary>
    /// A scheme was installed or removed (issue #674): the notices about missing schemes are read again, and the
    /// scheme lists show what is installed now (issue #676).
    /// </summary>
    private void ShowSchemeNotices(object? sender, EventArgs e)
    {
        foreach (var row in _rows) row.RefreshSchemeNotice();
        ListSchemes();
        MarkWhatIsInstalled();
    }

    /// <summary>Sets the scheme list after a scheme was installed or removed. Tests replace it.</summary>
    internal Action<TerminalSchemes> SetSchemes { get; set; } = App.SetTerminalSchemes;

    /// <summary>Gets the zip of a terminal scheme in the index, checked against the index. Tests replace it.</summary>
    internal Func<ThemeIndex, IndexScheme, CancellationToken, Task<byte[]>> GetSchemeZip { get; set; } =
        (index, scheme, cancel) => ThemeRepository.GetZipAsync(index, scheme, cancel);

    private void ListSchemes()
    {
        var selected = (SchemeList.SelectedItem as SchemeRow)?.Name;
        _schemeRows = [.. App.TerminalSchemes.All.Select(scheme =>
            new SchemeRow(scheme, scheme.Id is { } id && _schemes?.HasLicense(id) == true))];
        SchemeList.ItemsSource = _schemeRows;
        SchemeList.SelectedItem = _schemeRows.Find(row => row.Name == selected);
        MarkTheSchemeInUse();
    }

    /// <summary>
    /// Marks the scheme new terminals use (issue #681): the one chosen in Terminal Appearance, or for Match theme the one
    /// the theme's variant in use suggests, or the default when that isn't installed.
    /// </summary>
    private void MarkTheSchemeInUse()
    {
        var used = SchemeInUse.ForNewTerminals(App.Settings.TerminalColorScheme, _themes?.SuggestedTerminalScheme, App.TerminalSchemes);
        foreach (var row in _schemeRows) row.InUse = row.Scheme.Name == used.Name;
    }

    private void OnTerminalAppearanceChanged(object? sender, EventArgs e) => MarkTheSchemeInUse();

    /// <summary>Whether the lists show terminal schemes rather than themes (issue #676).</summary>
    internal bool ShowingSchemes => _showSchemes;

    /// <summary>Opens at Browse → Terminal schemes, as Terminal Appearance's Get more… does (issue #676).</summary>
    internal ManageThemesWindow AtBrowseSchemes()
    {
        ShowKind(schemes: true);
        Tabs.SelectedItem = BrowseTab;
        return this;
    }

    private void Kind_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true } button)
            ShowKind(button == InstalledSchemesSwitch || button == BrowseSchemesSwitch);
    }

    /// <summary>Shows themes or terminal schemes on both tabs, so the choice holds when switching tabs.</summary>
    internal void ShowKind(bool schemes)
    {
        _showSchemes = schemes;
        InstalledSchemesSwitch.IsChecked = BrowseSchemesSwitch.IsChecked = schemes;
        InstalledThemesSwitch.IsChecked = BrowseThemesSwitch.IsChecked = !schemes;
        ThemeList.IsVisible = !schemes;
        SchemeList.IsVisible = schemes;
        if (_browseListed) ShowBrowse(BrowseList);
    }

    private void MarkTheOneInUse(object? sender, EventArgs e)
    {
        foreach (var row in _rows) row.InUse = row.Id == _themes!.Current.Id;
        MarkWhatIsInstalled();
        // Another theme or variant may suggest another scheme.
        MarkTheSchemeInUse();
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
                Title          = "Import Theme or Terminal Scheme",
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

    /// <summary>
    /// Checks the theme in a zip file and installs it, without switching to it. A zip that holds a terminal scheme
    /// instead is installed as one (issue #676).
    /// </summary>
    internal async Task ImportAsync(Stream zip, string fileName)
    {
        byte[] bytes;
        try
        {
            bytes = ThemePackage.ReadZip(zip);
        }
        catch (InvalidDataException ex)
        {
            ShowResult("error", $"{fileName} wasn't imported.", [ex.Message]);
            return;
        }
        if (_schemes is not null && SchemePackage.IsSchemeZip(bytes))
        {
            await ImportSchemeAsync(bytes, fileName);
            return;
        }

        var package = _installed!.ReadZip(new MemoryStream(bytes, writable: false), fileName);
        if (package.Theme is not { } theme)
        {
            ShowResult("error", $"{fileName} wasn't imported.", package.Problems);
            return;
        }
        if (_installed.Contains(theme.Id)
            && !await Confirm("Replace Theme", $"A theme with the ID \"{theme.Id}\" is already installed. Replace it with \"{theme.Name}\" from {fileName}?", "Replace"))
            return;

        // From the Browse tab too: an imported theme is only sure to be in the other one's list.
        if (!Install(package, theme, "installed")) return;
        Tabs.SelectedIndex = 0;
        ShowKind(schemes: false);
    }

    /// <summary>Checks the terminal scheme in a zip file and installs it, then shows the terminal schemes.</summary>
    private async Task ImportSchemeAsync(byte[] zip, string fileName)
    {
        var package = _schemes!.ReadZip(new MemoryStream(zip, writable: false), fileName);
        if (package.Scheme is not { } scheme)
        {
            ShowResult("error", $"{fileName} wasn't imported.", package.Problems);
            return;
        }
        if (_schemes.Contains(scheme.Id!)
            && !await Confirm("Replace Terminal Scheme", $"A terminal scheme with the ID \"{scheme.Id}\" is already installed. Replace it with \"{scheme.Name}\" from {fileName}?", "Replace"))
            return;
        Tabs.SelectedIndex = 0;
        ShowKind(schemes: true);
        InstallScheme(package, "installed");
    }

    /// <summary>Installs a theme that was accepted, without switching to it, and says how it went.</summary>
    /// <param name="schemes">Installs the terminal schemes the theme brings once it is installed (issue #676), or null for none.</param>
    private bool Install(ThemePackage package, ThemeDefinition theme, string done,
        Func<(IReadOnlyList<string> Installed, IReadOnlyList<string> Problems)>? schemes = null)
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
        var with = "";
        if (schemes?.Invoke() is { } brought)
        {
            problems = [.. problems, .. brought.Problems];
            if (brought.Installed.Count > 0)
                with = $", with the terminal scheme{(brought.Installed.Count == 1 ? "" : "s")} {Names(brought.Installed)}";
        }
        if (problems.Count == 0) ShowResult(null, $"\"{theme.Name}\" was {done}{with}.", []);
        else ShowResult("warning", $"\"{theme.Name}\" was {done}{with}, but not everything in it can be used:", problems);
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
        _browseListed = false;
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
            _browseSchemeRows = _schemes is null ? [] :
            [
                .. index.Schemes
                    .Select(entry => (Entry: entry, Scheme: _schemes.ReadListed(entry)))
                    .Where(listed => listed.Scheme is not null)
                    .Select(listed => new BrowseSchemeRow(listed.Entry, listed.Scheme!))
                    .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
            // A theme row says which schemes installing it brings along.
            foreach (var row in _browseRows) row.Brings = BringsOf(SchemesOf(row.Theme));

            MarkWhatIsInstalled();
            BrowseList.ItemsSource = _browseRows;
            BrowseSchemeList.ItemsSource = _browseSchemeRows;

            var leftOut = index.Themes.Count - _browseRows.Count;
            _leftOutThemes = leftOut == 0 ? null : leftOut == 1
                ? "1 theme isn't listed, because this version of PolyTerm can't use it."
                : $"{leftOut} themes aren't listed, because this version of PolyTerm can't use them.";
            var schemesLeftOut = _schemes is null ? 0 : index.Schemes.Count - _browseSchemeRows.Count;
            _leftOutSchemes = schemesLeftOut == 0 ? null : schemesLeftOut == 1
                ? "1 terminal scheme isn't listed, because this version of PolyTerm can't use it."
                : $"{schemesLeftOut} terminal schemes aren't listed, because this version of PolyTerm can't use them.";
            _browseListed = true;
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

    /// <summary>Shows the loading or failed panel, or (for <see cref="BrowseList"/>) the list of what the switch shows.</summary>
    private void ShowBrowse(Control shown)
    {
        if (shown == BrowseList && _showSchemes) shown = BrowseSchemeList;
        foreach (var control in new Control[] { LoadingPanel, FailedPanel, BrowseList, BrowseSchemeList }) control.IsVisible = control == shown;
        var leftOut = shown == BrowseList ? _leftOutThemes : shown == BrowseSchemeList ? _leftOutSchemes : null;
        LeftOutText.Text = leftOut;
        LeftOutText.IsVisible = leftOut is not null;
    }

    /// <summary>
    /// The schemes in the repository that <paramref name="theme"/> suggests and installing it brings along (issue #676):
    /// those that aren't built in, matched by name as settings are. Each once.
    /// </summary>
    internal IReadOnlyList<IndexScheme> SchemesOf(ThemeDefinition theme)
    {
        if (_index is null || _schemes is null) return [];
        return
        [
            .. new[] { theme.Dark?.SuggestedTerminalScheme, theme.Light?.SuggestedTerminalScheme }
                .OfType<string>()
                .Where(name => !TerminalColorScheme.Exists(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => _browseSchemeRows.Find(row => row.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Entry)
                .OfType<IndexScheme>(),
        ];
    }

    private string? BringsOf(IReadOnlyList<IndexScheme> schemes) => schemes.Count switch
    {
        0 => null,
        1 => $"Brings the terminal scheme {NameOf(schemes[0])}",
        _ => $"Brings the terminal schemes {Names(schemes.Select(NameOf).ToList())}",
    };

    private string NameOf(IndexScheme entry) => $"\"{_browseSchemeRows.Find(row => row.Id == entry.Id)?.Name ?? entry.Id}\"";

    /// <summary>"A", "A and B", or "A, B and C".</summary>
    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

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
        if (_schemes is null) return;
        foreach (var row in _browseSchemeRows)
        {
            var same = _schemes.Matches(row.Entry);
            row.CanUpdate = !same && _schemes.Contains(row.Id);
            row.IsInstalled = same;
            row.CanInstall = !row.CanUpdate && !same;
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

        // Its schemes from the repository come with it, unless they are already installed as they are there (issue #676).
        var schemes = new List<(BrowseSchemeRow Row, SchemePackage? Package, string? Why)>();
        foreach (var entry in SchemesOf(row.Theme))
        {
            if (_browseSchemeRows.Find(r => r.Id == entry.Id) is not { } schemeRow || _schemes!.Matches(entry)) continue;
            try
            {
                schemes.Add((schemeRow, await SchemePackageOf(schemeRow), null));
            }
            catch (Exception ex) when (ex is ThemeDownloadException or InvalidDataException)
            {
                schemes.Add((schemeRow, null, ex.Message));
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested)
            {
                return;
            }
        }
        Install(package, row.Theme, replaces ? "updated" : "installed", schemes.Count == 0 ? null : () => InstallSchemes(schemes));
    }

    /// <summary>
    /// Installs the schemes a theme brings, after the theme itself (issue #676), and returns which were installed and
    /// the problems with the others, which don't undo the theme.
    /// </summary>
    private (IReadOnlyList<string> Installed, IReadOnlyList<string> Problems) InstallSchemes(
        IReadOnlyList<(BrowseSchemeRow Row, SchemePackage? Package, string? Why)> schemes)
    {
        var installed = new List<string>();
        var problems = new List<string>();
        foreach (var (row, package, why) in schemes)
        {
            if (package is null)
                problems.Add($"The terminal scheme \"{row.Name}\" couldn't be downloaded: {why}");
            else if (WriteScheme(package) is { } error)
                problems.Add($"The terminal scheme \"{row.Name}\" couldn't be installed: {error}");
            else
                installed.Add($"\"{row.Name}\"");
        }
        if (installed.Count > 0) ReloadSchemes();
        return (installed, problems);
    }

    /// <summary>
    /// Writes a scheme that was accepted to the data folder, or says why not: also when an installed scheme with
    /// another ID has its name, since settings tell schemes apart by name.
    /// </summary>
    private string? WriteScheme(SchemePackage package)
    {
        var scheme = package.Scheme!;
        if (App.TerminalSchemes.Get(scheme.Name) is { } other && other.Id != scheme.Id)
            return $"the installed scheme \"{other.Id}\" is already called \"{other.Name}\"";
        try
        {
            _schemes!.Install(package);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Reads the installed schemes again and gives the app the new list, which updates open terminals and these lists.</summary>
    private void ReloadSchemes() => SetSchemes(new TerminalSchemes(_schemes!.Load()));

    /// <summary>The files of a scheme in the repository, downloaded and checked once for each row.</summary>
    /// <exception cref="ThemeDownloadException">It couldn't be downloaded, or can't be used.</exception>
    internal async Task<SchemePackage> SchemePackageOf(BrowseSchemeRow row)
    {
        if (row.Package is { } have) return have;
        var cancel = _closed.Token;
        byte[] zip;
        await _downloads.WaitAsync(cancel);
        try
        {
            zip = await GetSchemeZip(_index!, row.Entry, cancel);
        }
        finally
        {
            _downloads.Release();
        }
        cancel.ThrowIfCancellationRequested();

        using var stream = new MemoryStream(zip, writable: false);
        var package = _schemes!.ReadZip(stream, row.Entry.Zip.Name);
        if (package.Scheme is not { } scheme || scheme.Id != row.Entry.Id)
            throw new ThemeDownloadException($"\"{row.Name}\" can't be used: {(package.Problems.Count > 0 ? string.Join(" ", package.Problems) : "its files aren't the ones the index describes")}");
        return row.Package = package;
    }

    private async void InstallScheme_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is BrowseSchemeRow row) await InstallSchemeAsync(row);
    }

    /// <summary>Installs a terminal scheme from the repository, or updates the installed one after asking (issue #676).</summary>
    internal async Task InstallSchemeAsync(BrowseSchemeRow row)
    {
        var replaces = _schemes!.Contains(row.Id) && !_schemes.Matches(row.Entry);
        if (replaces && !await Confirm("Update Terminal Scheme",
                $"Replace the installed \"{row.Name}\" with the copy in the themes repository? Any changes made to the installed copy will be lost.",
                "Update"))
            return;

        SchemePackage package;
        row.Busy = true;
        try
        {
            package = await SchemePackageOf(row);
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
        InstallScheme(package, replaces ? "updated" : "installed");
    }

    /// <summary>Installs a scheme that was accepted and says how it went.</summary>
    private void InstallScheme(SchemePackage package, string done)
    {
        var name = package.Scheme!.Name;
        if (WriteScheme(package) is { } error)
        {
            ShowResult("error", $"\"{name}\" couldn't be {done}.", [error]);
            return;
        }
        ReloadSchemes();
        SchemeList.SelectedItem = _schemeRows.Find(r => r.Name == name);
        var title = $"The terminal scheme \"{name}\" was {done}. Choose it in View → Terminal Appearance, or on a connection.";
        if (package.Problems.Count == 0) ShowResult(null, title, []);
        else ShowResult("warning", title, package.Problems);
    }

    private async void RemoveScheme_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SchemeRow row) await RemoveSchemeAsync(row);
    }

    /// <summary>
    /// Removes an installed scheme after asking (issue #676). Terminals using it show the default scheme, and the
    /// settings that name it are kept, so it comes back if it is installed again.
    /// </summary>
    internal async Task RemoveSchemeAsync(SchemeRow row)
    {
        if (row.Scheme.Id is not { } id) return;
        if (!await Confirm("Remove Terminal Scheme",
                $"Remove the terminal scheme \"{row.Name}\"? Terminals that use it show the default scheme until it is installed again.", "Remove"))
            return;
        try
        {
            _schemes!.Delete(id);
        }
        catch (Exception ex)
        {
            ShowResult("error", $"\"{row.Name}\" couldn't be removed.", [ex.Message]);
            return;
        }
        ReloadSchemes();
        ShowResult(null, $"The terminal scheme \"{row.Name}\" was removed.", []);
    }

    private async void SchemeLicense_Click(object? sender, RoutedEventArgs e)
    {
        switch ((sender as Control)?.DataContext)
        {
            case SchemeRow { Scheme.Id: { } id } row:
                await ShowLicenseAsync(row.Name, _schemes!.ReadLicense(id));
                break;
            case BrowseSchemeRow row:
                row.Busy = true;
                SchemePackage package;
                try
                {
                    package = await SchemePackageOf(row);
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
                break;
        }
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

    /// <summary>Which terminal schemes from the repository installing it brings (issue #676), or null for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private string? _brings;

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
            if (Brings is { } brings) parts.Add(brings);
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
