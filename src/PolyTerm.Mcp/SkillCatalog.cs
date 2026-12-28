using System.Collections.Frozen;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PolyTerm.Mcp;

/// <summary>
/// One file of a skill, as <c>resources/read</c> serves it. <paramref name="Digest"/> (<c>sha256:</c> and 64 lowercase
/// hex digits) and <paramref name="Size"/> are those of <paramref name="Text"/> in UTF-8.
/// </summary>
internal sealed record SkillFile(string Uri, string MimeType, string Text, string Digest, long Size);

/// <summary>
/// A skill: the URI of its <c>SKILL.md</c>, every field of that file's frontmatter, and all its files,
/// <c>SKILL.md</c> first.
/// </summary>
internal sealed record Skill(string Uri, IReadOnlyDictionary<string, string> Frontmatter, IReadOnlyList<SkillFile> Files)
{
    public string Name => Frontmatter["name"];
    public string Description => Frontmatter["description"];
}

/// <summary>
/// The Agent Skills built into <c>polyterm-mcp</c>, for MCP's Skills extension
/// (<c>io.modelcontextprotocol/skills</c>, issue #824). A folder with a <c>SKILL.md</c> in it, under this project's
/// <c>Skills</c> folder, is a skill: <c>Skills/polyterm/SKILL.md</c> is <c>skill://polyterm/SKILL.md</c>.
/// <para/>
/// A client refuses a skill whose files or frontmatter don't match what was listed, so anything that could make them
/// differ throws here, where the tests find it.
/// </summary>
internal sealed partial class SkillCatalog
{
    private const string ResourcePrefix = "Skills/";
    private const string UriPrefix = "skill://";
    private const string SkillFileName = "SKILL.md";

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Lazy<SkillCatalog> s_embedded = new(LoadEmbedded);

    private readonly FrozenDictionary<string, Skill> _skills;
    private readonly FrozenDictionary<string, SkillFile> _files;

    private SkillCatalog(IReadOnlyList<Skill> skills, IEnumerable<SkillFile> files)
    {
        Skills  = skills;
        _skills = skills.ToFrozenDictionary(s => s.Uri, StringComparer.Ordinal);
        _files  = files.ToFrozenDictionary(f => f.Uri, StringComparer.Ordinal);
    }

    /// <summary>The skills built into this program.</summary>
    public static SkillCatalog Embedded => s_embedded.Value;

    /// <summary>Every skill, in the order of their URIs.</summary>
    public IReadOnlyList<Skill> Skills { get; }

    /// <summary>The skill whose <c>SKILL.md</c> has this URI, or null if there is none.</summary>
    public Skill? Get(string uri) => _skills.GetValueOrDefault(uri);

    /// <summary>The file with this URI, or null if there is none.</summary>
    public SkillFile? Read(string uri) => _files.GetValueOrDefault(uri);

    /// <summary>Builds a catalogue from files given by their path under the skills folder, such as <c>polyterm/SKILL.md</c>.</summary>
    /// <exception cref="InvalidDataException">A file isn't one that can be served, or a skill isn't valid.</exception>
    internal static SkillCatalog Create(IEnumerable<(string Path, byte[] Content)> files)
    {
        var all = files.Select(f => ToSkillFile(f.Path, f.Content)).OrderBy(f => f.Uri, StringComparer.Ordinal).ToList();

        var skills = all.Where(f => f.Uri.EndsWith("/" + SkillFileName, StringComparison.Ordinal))
            .Select(main => ToSkill(main, all)).ToList();

        if (all.Find(f => !skills.Exists(s => s.Files.Contains(f))) is { } stray)
            throw new InvalidDataException($"{stray.Uri} isn't in a folder with a {SkillFileName}.");
        return new SkillCatalog(skills, all);
    }

    private static SkillCatalog LoadEmbedded()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return Create(assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var content = new MemoryStream();
                stream.CopyTo(content);
                return (name[ResourcePrefix.Length..], content.ToArray());
            }));
    }

    private static SkillFile ToSkillFile(string path, byte[] content)
    {
        var uri = UriPrefix + path.Replace('\\', '/'); // a build on Windows puts backslashes in resource names

        // All text, so that line endings can be made the same whichever system the source was checked out on.
        var mimeType = Path.GetExtension(uri) switch
        {
            ".md"  => "text/markdown",
            ".txt" => "text/plain",
            _      => throw new InvalidDataException($"{uri}: only .md and .txt files can be served."),
        };

        string text;
        try { text = s_strictUtf8.GetString(content).ReplaceLineEndings("\n"); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"{uri} isn't UTF-8.", ex); }

        var served = s_strictUtf8.GetBytes(text);
        return new SkillFile(uri, mimeType, text, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(served)), served.Length);
    }

    private static Skill ToSkill(SkillFile main, List<SkillFile> all)
    {
        var frontmatter = ParseFrontmatter(main);
        var folder = main.Uri[..^SkillFileName.Length];

        var name = frontmatter.GetValueOrDefault("name", "");
        if (name.Length > 64 || !SkillName().IsMatch(name))
            throw new InvalidDataException($"{main.Uri}: the name has to be 1 to 64 lowercase letters, digits and single hyphens.");
        if (!folder.EndsWith($"/{name}/", StringComparison.Ordinal))
            throw new InvalidDataException($"{main.Uri}: the name '{name}' isn't the name of its folder.");
        if (frontmatter.GetValueOrDefault("description", "").Length is 0 or > 1024)
            throw new InvalidDataException($"{main.Uri}: the description has to be 1 to 1024 characters.");

        var others = all.Where(f => f != main && f.Uri.StartsWith(folder, StringComparison.Ordinal));
        return new Skill(main.Uri, frontmatter, [main, .. others]);
    }

    /// <summary>
    /// Reads the frontmatter's <c>name: value</c> lines. Clients read it as YAML and compare the two, so any line that
    /// YAML could read another way (quotes, lists, numbers, a comment, a value over several lines) is refused.
    /// </summary>
    private static Dictionary<string, string> ParseFrontmatter(SkillFile file)
    {
        var lines = file.Text.Split('\n');
        var end = lines[0] == "---" ? Array.IndexOf(lines, "---", 1) : -1;
        if (end < 0)
            throw new InvalidDataException($"{file.Uri} has to start with frontmatter between two --- lines.");

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines[1..end])
        {
            var match = FrontmatterLine().Match(line);
            var value = match.Groups["value"].Value;
            if (!match.Success || value.Contains(": ", StringComparison.Ordinal) || value.Contains(" #", StringComparison.Ordinal)
                || value.EndsWith(':') || NotAString().IsMatch(value))
                throw new InvalidDataException($"{file.Uri}: only plain 'name: text' lines are supported in the frontmatter, not '{line}'.");
            if (!fields.TryAdd(match.Groups["name"].Value, value))
                throw new InvalidDataException($"{file.Uri}: '{match.Groups["name"].Value}' is in the frontmatter twice.");
        }
        return fields;
    }

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z")]
    private static partial Regex SkillName();

    // Starting with a letter keeps out every character that means something to YAML there, and all numbers and dates.
    [GeneratedRegex(@"^(?<name>[a-z][a-z-]*): (?<value>[A-Za-z][^\t]*(?<! ))\z")]
    private static partial Regex FrontmatterLine();

    [GeneratedRegex(@"^(true|false|yes|no|on|off|y|n|null)\z", RegexOptions.IgnoreCase)]
    private static partial Regex NotAString();
}
