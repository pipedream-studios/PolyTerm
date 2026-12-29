namespace PolyTerm.Mcp;

/// <summary>
/// Serves a <see cref="SkillCatalog"/> through MCP's Skills extension (issue #824): <c>skills/list</c> and
/// <c>skills/get</c> describe the skills, and <c>resources/read</c> gives their files. Declaring the extension means
/// declaring <c>resources</c> too, and that means answering <c>resources/list</c>.
/// </summary>
internal static class SkillsFeature
{
    public const string ExtensionId = "io.modelcontextprotocol/skills";

    /// <summary>
    /// Not to be kept. A client refuses a file that doesn't match the digest it was told, and may keep an answer
    /// across restarts, so after an update an old one could make the skill fail to load, or have the user approve
    /// a version that's no longer served. Asking again costs one line over stdio.
    /// </summary>
    private static readonly McpCacheHint AskEveryTime = new(TimeSpan.Zero, Public: true);

    public static McpFeature Create(SkillCatalog catalog) => new()
    {
        Capabilities = { ["resources"] = new { } },
        Extensions   = { [ExtensionId] = new { } },
        Methods      =
        {
            ["skills/list"]    = Method(_ => new() { ["skills"] = catalog.Skills.Select(Entry).ToArray() }),
            ["skills/get"]     = Method(request => new() { ["skill"] = Entry(Find(request, catalog.Get, "Skill")) }),
            ["resources/list"] = Method(_ => new() { ["resources"] = catalog.Skills.SelectMany(Resources).ToArray() }),
            ["resources/read"] = Method(request =>
            {
                var file = Find(request, catalog.Read, "Resource");
                return new() { ["contents"] = new[] { new { uri = file.Uri, mimeType = file.MimeType, text = file.Text } } };
            }),
        },
    };

    private static McpMethod Method(Func<McpRequestContext, Dictionary<string, object?>> answer) =>
        new((request, _) => Task.FromResult(answer(request)), AskEveryTime);

    /// <summary>What <paramref name="lookUp"/> has for the request's <c>uri</c>.</summary>
    /// <exception cref="McpException">There's no <c>uri</c>, or nothing with it.</exception>
    private static T Find<T>(McpRequestContext request, Func<string, T?> lookUp, string kind) where T : class
    {
        var uri = McpRequestContext.AsString(McpRequestContext.Property(request.Params, "uri"))
            ?? throw new McpException(McpErrorCode.InvalidParams, $"{request.Method} needs a \"uri\" string");
        return lookUp(uri) ?? throw new McpException(McpErrorCode.InvalidParams, $"{kind} not found", new { uri });
    }

    private static object Entry(Skill skill) => new
    {
        uri         = skill.Uri,
        frontmatter = skill.Frontmatter,
        resources   = skill.Files.Select(f => new { uri = f.Uri, digest = f.Digest, size = f.Size }).ToArray(),
    };

    // SKILL.md goes by the skill's name and description, as the extension asks. Other files go by their path in the skill.
    private static IEnumerable<object> Resources(Skill skill)
    {
        var main   = skill.Files[0];
        var folder = main.Uri[..(main.Uri.LastIndexOf('/') + 1)];

        yield return new { uri = main.Uri, name = skill.Name, description = skill.Description, mimeType = main.MimeType, size = main.Size };
        foreach (var file in skill.Files.Skip(1))
            yield return new { uri = file.Uri, name = file.Uri[folder.Length..], mimeType = file.MimeType, size = file.Size };
    }
}
