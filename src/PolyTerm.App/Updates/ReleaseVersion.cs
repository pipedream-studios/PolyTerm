using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace PolyTerm.App.Updates;

/// <summary>
/// A version of PolyTerm, ordered as SemVer orders them (issue #685): 1.10.0 is newer than 1.9.0, and 1.5.0 is newer
/// than 1.5.0-beta.1. Build metadata (<c>+abc123</c>) is dropped, because it says nothing about which is newer.
/// </summary>
internal sealed partial record ReleaseVersion(int Major, int Minor, int Patch, string PreRelease = "") : IComparable<ReleaseVersion>
{
    [GeneratedRegex(@"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z.-]+)?\z")]
    private static partial Regex Pattern { get; }

    /// <summary>The version this PolyTerm was built as, or null if the build has none that can be read.</summary>
    public static ReleaseVersion? Running { get; } = Parse(
        typeof(ReleaseVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>Reads <c>1.4.0</c>, or a release's tag, <c>v1.4.0</c>. Null for anything else.</summary>
    public static ReleaseVersion? Parse(string? text)
    {
        if (text is null || Pattern.Match(text) is not { Success: true } match) return null;
        return Number(1) is { } major && Number(2) is { } minor && Number(3) is { } patch
            ? new ReleaseVersion(major, minor, patch, match.Groups[4].Value)
            : null;

        int? Number(int group) =>
            int.TryParse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var order = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        return order != 0 ? order : ComparePreRelease(PreRelease, other.PreRelease);
    }

    public bool IsNewerThan(ReleaseVersion other) => CompareTo(other) > 0;

    /// <summary>As it's written in a file name: <c>1.4.0</c>, with no <c>v</c>.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}") + (PreRelease.Length > 0 ? "-" + PreRelease : "");

    private static int ComparePreRelease(string left, string right)
    {
        // A finished version is newer than any pre-release of it.
        if (left.Length == 0 || right.Length == 0) return right.Length.CompareTo(left.Length);

        var lefts = left.Split('.');
        var rights = right.Split('.');
        for (var i = 0; i < Math.Min(lefts.Length, rights.Length); i++)
        {
            var order = CompareIdentifier(lefts[i], rights[i]);
            if (order != 0) return order;
        }
        return lefts.Length.CompareTo(rights.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftIsNumber = left.All(char.IsAsciiDigit);
        var rightIsNumber = right.All(char.IsAsciiDigit);
        if (leftIsNumber != rightIsNumber) return leftIsNumber ? -1 : 1; // Numbers come before words.
        if (!leftIsNumber) return string.CompareOrdinal(left, right);

        // By length first, so a number too long for an int still compares.
        left = left.TrimStart('0');
        right = right.TrimStart('0');
        return left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);
    }
}
