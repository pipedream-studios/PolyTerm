using System.Text.Json;

namespace PolyTerm.Engine;

/// <summary>
/// The one rule for which username a protocol signs in with (issue #347): the profile's <c>username</c>
/// setting, then the credential's username. Each protocol picks its own last fallback for when neither
/// has one. Blank counts as missing, because a vault entry with no username can resolve to <c>""</c>.
/// </summary>
public static class UsernameResolver
{
    /// <summary>The username from the profile or else the credential, or null if neither has one.</summary>
    public static string? Resolve(IReadOnlyDictionary<string, JsonElement> settings, CredentialMaterial? credential)
    {
        if (settings.TryGetValue("username", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } fromProfile && !string.IsNullOrWhiteSpace(fromProfile))
            return fromProfile;

        return string.IsNullOrWhiteSpace(credential?.Username) ? null : credential.Username;
    }
}
