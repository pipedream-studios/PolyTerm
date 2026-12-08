// Checks themes with the app's own loader (issue #563), for authors and for the PolyTerm-Themes repository's
// pull requests. How to run it: docs/themes.md. Exits with 0 if every theme is good, 1 if one isn't, and 2 if
// there was nothing to check.

using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Themes.Fluent;
using PolyTerm.App.Themes;
using PolyTerm.ThemeCheck;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: ThemeCheck <a theme's folder, or a folder of theme folders>");
    return 2;
}

AppBuilder.Configure<CheckApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var results = ThemeChecker.Check(args[0], ThemeBase.FromApplication(Application.Current!));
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
