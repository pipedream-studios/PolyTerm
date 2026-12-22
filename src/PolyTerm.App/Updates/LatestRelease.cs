using System.Runtime.InteropServices;
using System.Text.Json;

namespace PolyTerm.App.Updates;

/// <summary>A published PolyTerm release, from GitHub's answer about the latest one (issue #685).</summary>
/// <param name="Version">From its tag.</param>
/// <param name="Notes">The release notes, in Markdown. Empty when it has none.</param>
/// <param name="FileNames">The files that can be downloaded.</param>
internal sealed record LatestRelease(ReleaseVersion Version, string Notes, IReadOnlyList<string> FileNames)
{
    /// <summary>The release's own page. Made from the version, so nothing in GitHub's answer can point it elsewhere.</summary>
    public string PageUrl => $"https://github.com/pipedream-studios/PolyTerm/releases/tag/v{Version}";

    /// <summary>The platform part of this PolyTerm's file names, such as <c>osx-arm64</c>.</summary>
    public static string RunningPlatform { get; } =
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")
        + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    /// <summary>Whether it has a file for <paramref name="platform"/>, whose name goes on with <c>.zip</c>, <c>.tar.gz</c> and so on.</summary>
    public bool IsFor(string platform) =>
        FileNames.Any(name => name.StartsWith($"PolyTerm-{Version}-{platform}.", StringComparison.Ordinal));

    /// <summary>Reads GitHub's answer.</summary>
    /// <exception cref="InvalidDataException">It isn't a release that can be read.</exception>
    public static LatestRelease Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var release = document.RootElement;
            var version = ReleaseVersion.Parse(release.GetProperty("tag_name").GetString())
                ?? throw new InvalidDataException("the release's tag isn't a version");
            // GitHub sends null when a release has no notes.
            var notes = release.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
            var files = release.GetProperty("assets").EnumerateArray()
                .Where(asset => asset.GetProperty("state").GetString() == "uploaded")
                .Select(asset => asset.GetProperty("name").GetString() ?? "")
                .ToList();
            return new LatestRelease(version, notes, files);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("it isn't in the form GitHub sends a release in", ex);
        }
    }
}
