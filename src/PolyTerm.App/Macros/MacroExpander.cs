using System.Globalization;
using PolyTerm.Engine;

namespace PolyTerm.App.Macros;

/// <summary>
/// Expands the fixed built-in variable tokens in a macro body. Variables always resolve against
/// the active tab's profile/title — there is no per-session resolution for a broadcast macro,
/// since a broadcast has no single well-defined profile to draw from.
/// </summary>
internal static class MacroExpander
{
    /// <param name="loginUsername">The active session's <see cref="IProtocolSession.LoginUsername"/>.</param>
    public static string Expand(string template, ConnectionProfile? profile, string? sessionTitle,
        string? loginUsername = null)
    {
        if (profile is null)
            return template.Replace("{{sessionTitle}}", sessionTitle ?? "");

        return template
            .Replace("{{host}}", profile.Host ?? "")
            .Replace("{{port}}", profile.Port?.ToString(CultureInfo.InvariantCulture) ?? "")
            .Replace("{{name}}", profile.Name)
            // The session's own answer first: it may have taken the username from the credential, which
            // isn't available here. Without one, the profile's, then the OS user.
            .Replace("{{username}}", loginUsername
                ?? UsernameResolver.Resolve(profile.Settings, credential: null)
                ?? Environment.UserName)
            .Replace("{{sessionTitle}}", sessionTitle ?? "");
    }
}
