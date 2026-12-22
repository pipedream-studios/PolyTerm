// Checks themes with the app's own loader (issue #563), for authors and for the PolyTerm-Themes repository's
// pull requests, and with --publish builds what that repository publishes for Browse (issue #628). How to run
// it: docs/themes.md. Exits with 0 if every theme is good, 1 if one isn't, and 2 if there was nothing to check
// or the arguments were wrong.

using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Themes.Fluent;
using PolyTerm.App.Themes;
using PolyTerm.ThemeCheck;

const string Usage = """
    Usage: ThemeCheck [--schemes <a folder of terminal scheme folders>] <a theme's folder, or a folder of theme folders>
           ThemeCheck [--schemes <a folder of terminal scheme folders>] --publish <empty output folder> --tag <release tag> <a folder of theme folders>
    """;

string? output = null, tag = null, themes = null, schemes = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--publish" when output is null && i + 1 < args.Length: output = args[++i]; break;
        case "--tag" when tag is null && i + 1 < args.Length: tag = args[++i]; break;
        case "--schemes" when schemes is null && i + 1 < args.Length: schemes = args[++i]; break;
        case var other when themes is null && !other.StartsWith("--", StringComparison.Ordinal): themes = other; break;
        default: return Usage2();
    }
}
if (themes is null || !Directory.Exists(themes) || (schemes is not null && !Directory.Exists(schemes)) || (output is null) != (tag is null))
    return Usage2();

AppBuilder.Configure<CheckApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var baseColors = ThemeBase.FromApplication(Application.Current!);
IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> results;
if (output is not null)
{
    var (index, published) = ThemePublisher.Publish(themes, output, tag!, baseColors, schemes);
    results = published;
    if (index is not null)
        Console.WriteLine($"Wrote the index and {index.Themes.Count} theme zips{(schemes is null ? "" : $" and {index.Schemes.Count} scheme zips")} to {Plain(output)}.");
}
else
{
    results = ThemeChecker.Check(themes, baseColors, schemes);
}

if (results.Count == 0)
{
    Console.Error.WriteLine("There are no themes there.");
    return 2;
}

foreach (var (name, problems) in results)
{
    Console.WriteLine(problems.Count == 0 ? $"OK      {Plain(name)}" : $"FAILED  {Plain(name)}");
    foreach (var problem in problems) Console.WriteLine($"        - {Plain(problem)}");
}
return results.All(result => result.Problems.Count == 0) ? 0 : 1;

static int Usage2()
{
    Console.Error.WriteLine(Usage);
    return 2;
}

// Messages quote the theme. A line break in one could pass for a command to the CI runner that prints it.
static string Plain(string text) => string.Concat(text.Select(c => char.IsControl(c) ? '?' : c));

/// <summary>An app with the colours themes are laid over, as App.axaml sets them up, and nothing else.</summary>
internal sealed class CheckApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add(
            (IResourceProvider)AvaloniaXamlLoader.Load(new Uri("avares://PolyTerm/Themes/Tokens.axaml")));
    }
}
