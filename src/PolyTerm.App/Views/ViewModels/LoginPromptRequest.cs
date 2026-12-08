namespace PolyTerm.App.ViewModels;

/// <summary>What the login dialog shows (issues #412, #556).</summary>
/// <param name="ConnectionName">The connection being opened.</param>
/// <param name="Message">Why a login is being asked for.</param>
/// <param name="Username">The username that was tried, to pre-fill. Null if there wasn't one.</param>
/// <param name="Domain">The domain that was tried, likewise.</param>
/// <param name="CanSave">Whether the dialog offers to save the login to the connection (issue #413).</param>
/// <param name="Save">Whether that offer starts ticked: true once the user has ticked it for an earlier attempt of the same connect.</param>
/// <param name="PasswordOnly">True when the protocol has no username (classic VNC; issue #556) — hides the username and domain boxes.</param>
/// <param name="ShowDomain">Whether to show the optional domain box (true for RDP, false for SSH and password-only prompts).</param>
public sealed record LoginPromptRequest(
    string ConnectionName,
    string Message,
    string? Username,
    string? Domain,
    bool CanSave = false,
    bool Save = false,
    bool PasswordOnly = false,
    bool ShowDomain = true);
