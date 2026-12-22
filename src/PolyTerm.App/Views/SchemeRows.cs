using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>A piece of a scheme's sample line: text in one of its colours.</summary>
internal sealed record SampleRun(string Text, IBrush Brush);

/// <summary>
/// What the Installed and Browse lists show of a terminal scheme (issue #676): its name and details, a strip of its
/// background, foreground and 16 colours, and a sample line drawn in it.
/// </summary>
internal abstract partial class SchemeRowBase(TerminalColorScheme scheme) : ObservableObject
{
    public TerminalColorScheme Scheme { get; } = scheme;

    public string Name => Scheme.Name;

    public string? Description => Scheme.Description;

    /// <summary>Where it comes from, and what it says about its author and licence.</summary>
    public string Details => string.Join(" · ", new[]
    {
        Origin,
        Scheme.Author is { } author ? $"by {author}" : null,
        Scheme.License,
    }.OfType<string>());

    /// <summary>"Built-in" or "Installed", or null in the Browse list, where everything is from the repository.</summary>
    protected abstract string? Origin { get; }

    /// <summary>The background, the foreground, then ANSI 0 to 15.</summary>
    public IReadOnlyList<IBrush> Strip { get; } =
        [new ImmutableSolidColorBrush(scheme.Background), new ImmutableSolidColorBrush(scheme.Foreground),
         .. scheme.Ansi.Select(color => new ImmutableSolidColorBrush(color))];

    public IBrush SampleBackground { get; } = new ImmutableSolidColorBrush(scheme.Background);

    /// <summary>A prompt, a command and some output, in the colours a shell would usually give them.</summary>
    public IReadOnlyList<SampleRun> Sample { get; } = SampleOf(scheme);

    public string StripLabel => $"Colours of {Name}";

    public string SampleLabel => $"Sample of {Name}";

    public string LicenseLabel => $"Licence of {Name}";

    internal static IReadOnlyList<SampleRun> SampleOf(TerminalColorScheme scheme)
    {
        IBrush Ansi(int i) => new ImmutableSolidColorBrush(scheme.Ansi[i]);
        var text = new ImmutableSolidColorBrush(scheme.Foreground);
        return
        [
            new("user@host", Ansi(2)), new(":", text), new("~", Ansi(4)), new("$ ls ", text),
            new("docs ", Ansi(12)), new("run.sh ", Ansi(10)), new("error ", Ansi(1)), new("warn ", Ansi(3)),
            new("link ", Ansi(6)), new("tag", Ansi(5)),
        ];
    }

    public abstract string AccessibleName { get; }

    public override string ToString() => AccessibleName;
}

/// <summary>A scheme in the Installed list's terminal schemes: built in, or installed and removable.</summary>
internal sealed partial class SchemeRow(TerminalColorScheme scheme, bool hasLicense) : SchemeRowBase(scheme)
{
    protected override string Origin => Scheme.IsBuiltIn ? "Built-in" : "Installed";

    public bool HasLicense => hasLicense;

    /// <summary>Only installed schemes can be removed.</summary>
    public bool CanRemove => !Scheme.IsBuiltIn;

    public string RemoveLabel => $"Remove {Name}";

    /// <summary>New terminals use it: the app-wide choice, or what Match theme gives (issue #681).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _inUse;

    public override string AccessibleName => InUse ? $"{Name}, {Details}, In use" : $"{Name}, {Details}";
}

/// <summary>A scheme in the themes repository, in the Browse list's terminal schemes.</summary>
internal sealed partial class BrowseSchemeRow(IndexScheme entry, TerminalColorScheme scheme) : SchemeRowBase(scheme)
{
    /// <summary>What the index says about the scheme: its files and hashes.</summary>
    public IndexScheme Entry { get; } = entry;

    public string Id => Entry.Id;

    protected override string? Origin => null;

    /// <summary>The repository's copy has a licence file, whose text is downloaded with the scheme when it is asked for.</summary>
    public bool HasLicense => Entry.Files.Any(file => file.Name == ThemeLicense.FileName);

    /// <summary>The scheme's files, once its zip has been downloaded and checked, or null.</summary>
    public SchemePackage? Package { get; set; }

    public string InstallLabel => $"Install {Name}";

    public string UpdateLabel => $"Update {Name}";

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    private bool _canInstall;

    /// <summary>It is installed, but its files differ from the repository's.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _canUpdate;

    /// <summary>It is installed, with the repository's files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _isInstalled;

    public override string AccessibleName =>
        string.Join(", ", new[] { Name, Details, IsInstalled ? "Installed" : CanUpdate ? "Update available" : null }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
}
