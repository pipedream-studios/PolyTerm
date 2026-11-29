using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>What the user answered in the login dialog.</summary>
/// <param name="Login">The login to connect with.</param>
/// <param name="Save">Whether to save it to the connection once it has connected (issue #413).</param>
public sealed record LoginPromptResult(TypedLogin Login, bool Save);
