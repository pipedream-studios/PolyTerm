using System.Text.Json;

namespace PolyTerm.Engine;

/// <summary>An inherited property value paired with the ancestor folder that supplied it.</summary>
public sealed record InheritedValue<T>(T Value, ConnectionProfile Source);

/// <summary>
/// Effective values inherited from a profile's ancestor chain, each paired with the nearest ancestor
/// folder that supplied a value (or null when no ancestor sets that field).
/// </summary>
public sealed record InheritedValues(
    InheritedValue<string>? Host,
    InheritedValue<int>? Port,
    InheritedValue<CredentialReference>? Credential,
    InheritedValue<string>? Username);

/// <summary>
/// Shared folder-inheritance resolution rules used by both <see cref="IProfileStore.ResolveAsync"/>
/// and in-memory callers (UI previews, MCP connection listings, CLI). Ancestors are walked from the
/// immediate parent up to the root so the nearest ancestor with a non-empty value wins.
/// </summary>
public static class ProfileInheritance
{
    /// <summary>Key in <see cref="ConnectionProfile.Settings"/> inherited under <see cref="InheritanceMask.Settings"/>.</summary>
    public const string UsernameSettingKey = "username";

    /// <summary>
    /// Walks <paramref name="byId"/> from <paramref name="parentId"/> up to the root, returning ancestors
    /// ordered nearest-first. Stops cleanly if a parent is missing or if a cycle is encountered.
    /// </summary>
    public static IReadOnlyList<ConnectionProfile> GetAncestors(
        Guid? parentId,
        IReadOnlyDictionary<Guid, ConnectionProfile> byId,
        Guid? excludeId = null)
    {
        if (parentId is null)
            return [];

        var ancestors = new List<ConnectionProfile>();
        var visited = new HashSet<Guid>();
        if (excludeId is { } self)
            visited.Add(self);

        var currentId = parentId;
        while (currentId is { } id && visited.Add(id) && byId.TryGetValue(id, out var parent))
        {
            ancestors.Add(parent);
            currentId = parent.ParentId;
        }

        return ancestors;
    }

    /// <summary>
    /// Computes the nearest non-empty <c>Host</c>, <c>Port</c>, <c>Credential</c>, and <c>Username</c>
    /// across <paramref name="ancestorsNearestFirst"/>, recording which ancestor folder supplied each one.
    /// </summary>
    public static InheritedValues ResolveFromAncestors(IReadOnlyList<ConnectionProfile> ancestorsNearestFirst)
    {
        InheritedValue<string>? host = null;
        InheritedValue<int>? port = null;
        InheritedValue<CredentialReference>? credential = null;
        InheritedValue<string>? username = null;

        foreach (var ancestor in ancestorsNearestFirst)
        {
            if (host is null && !string.IsNullOrWhiteSpace(ancestor.Host))
                host = new InheritedValue<string>(ancestor.Host, ancestor);

            if (port is null && ancestor.Port is { } ancestorPort)
                port = new InheritedValue<int>(ancestorPort, ancestor);

            if (credential is null && ancestor.Credential is { } ancestorCred)
                credential = new InheritedValue<CredentialReference>(ancestorCred, ancestor);

            if (username is null && TryGetNonEmptyUsername(ancestor.Settings, out var ancestorUsername))
                username = new InheritedValue<string>(ancestorUsername, ancestor);

            if (host is not null && port is not null && credential is not null && username is not null)
                break;
        }

        return new InheritedValues(host, port, credential, username);
    }

    /// <summary>
    /// Applies inherited values from <paramref name="ancestorsNearestFirst"/> onto <paramref name="profile"/>
    /// in place. Only fills fields whose matching <see cref="InheritanceMask"/> bit is set and whose own
    /// value on <paramref name="profile"/> is null or blank. Under <see cref="InheritanceMask.Settings"/>,
    /// only <see cref="UsernameSettingKey"/> is inherited; other keys (such as <c>mcpPolicy</c>) stay local.
    /// </summary>
    public static void Apply(ConnectionProfile profile, IReadOnlyList<ConnectionProfile> ancestorsNearestFirst)
    {
        if (profile.Inherit == InheritanceMask.None || ancestorsNearestFirst.Count == 0)
            return;

        var inherited = ResolveFromAncestors(ancestorsNearestFirst);

        if (profile.Inherit.HasFlag(InheritanceMask.Host)
            && string.IsNullOrWhiteSpace(profile.Host)
            && inherited.Host is not null)
        {
            profile.Host = inherited.Host.Value;
        }

        if (profile.Inherit.HasFlag(InheritanceMask.Port)
            && profile.Port is null
            && inherited.Port is not null)
        {
            profile.Port = inherited.Port.Value;
        }

        if (profile.Inherit.HasFlag(InheritanceMask.Credential)
            && profile.Credential is null
            && inherited.Credential is not null)
        {
            profile.Credential = inherited.Credential.Value;
        }

        if (profile.Inherit.HasFlag(InheritanceMask.Settings)
            && !TryGetNonEmptyUsername(profile.Settings, out _)
            && inherited.Username is not null)
        {
            profile.Settings[UsernameSettingKey] = JsonSerializer.SerializeToElement(inherited.Username.Value);
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="profile"/> with folder inheritance applied from <paramref name="byId"/>,
    /// without mutating <paramref name="profile"/> or its <see cref="ConnectionProfile.Settings"/> dictionary.
    /// </summary>
    public static ConnectionProfile Resolve(
        ConnectionProfile profile,
        IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var copy = new ConnectionProfile
        {
            Id         = profile.Id,
            ParentId   = profile.ParentId,
            IsFolder   = profile.IsFolder,
            Name       = profile.Name,
            ProtocolId = profile.ProtocolId,
            Host       = profile.Host,
            Port       = profile.Port,
            Credential = profile.Credential,
            Settings   = new Dictionary<string, JsonElement>(profile.Settings),
            Inherit    = profile.Inherit,
            CreatedAt  = profile.CreatedAt,
            UpdatedAt  = profile.UpdatedAt,
        };

        if (copy.Inherit == InheritanceMask.None || copy.ParentId is null)
            return copy;

        var ancestors = GetAncestors(copy.ParentId, byId, copy.Id);
        Apply(copy, ancestors);
        return copy;
    }

    /// <summary>Reads a non-blank <c>"username"</c> string from <paramref name="settings"/>, if present.</summary>
    public static bool TryGetNonEmptyUsername(
        IReadOnlyDictionary<string, JsonElement> settings,
        out string username)
    {
        if (settings.TryGetValue(UsernameSettingKey, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                username = value;
                return true;
            }
        }

        username = string.Empty;
        return false;
    }
}
