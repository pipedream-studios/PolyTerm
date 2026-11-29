namespace PolyTerm.App.ViewModels;

/// <summary>What the login dialog shows (issue #412).</summary>
/// <param name="ConnectionName">The connection being opened.</param>
/// <param name="Message">Why a login is being asked for.</param>
/// <param name="Username">The username that was tried, to pre-fill. Null if there wasn't one.</param>
/// <param name="Domain">The domain that was tried, likewise.</param>
public sealed record LoginPromptRequest(string ConnectionName, string Message, string? Username, string? Domain);
