namespace PolyTerm.Engine;

/// <summary>
/// A login the user typed, to use for one connect in place of the connection's own (issue #412). The engine
/// never saves it; the app does if the user asks, once it has connected (issue #413). Not a record on purpose:
/// a generated <c>ToString</c> would put the password into anything that printed one.
/// </summary>
public sealed class TypedLogin
{
    public required string Username { get; init; }

    public required string Password { get; init; }

    /// <summary>The Windows domain, or null for none.</summary>
    public string? Domain { get; init; }
}
