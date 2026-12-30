namespace PolyTerm.App.ViewModels;

/// <summary>What the key passphrase dialog shows (issue #858).</summary>
/// <param name="ConnectionName">The connection being opened.</param>
/// <param name="Message">Why a passphrase is being asked for, naming the key file.</param>
public sealed record KeyPassphraseRequest(string ConnectionName, string Message);

/// <summary>
/// What the user answered in the key passphrase dialog. Not a record: a generated <c>ToString</c> would put the
/// passphrase into anything that printed one.
/// </summary>
/// <param name="passphrase">Null to go on without the key.</param>
public sealed class KeyPassphraseAnswer(string? passphrase)
{
    public string? Passphrase { get; } = passphrase;
}
