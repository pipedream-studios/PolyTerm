namespace PolyTerm.Engine;

/// <summary>
/// What the user answered when asked for the passphrases of SSH key files, for one connect (issue #858). Nothing here
/// is ever saved. Not a record, and without a <c>ToString</c>, for the same reason as <see cref="TypedLogin"/>.
/// </summary>
public sealed class TypedKeyPassphrases
{
    private readonly Dictionary<string, string?> _answers = new(StringComparer.Ordinal);

    /// <summary>Records the answer for a key file, replacing an earlier one.</summary>
    /// <param name="keyPath">The file, as <see cref="KeyPassphraseNeededException.KeyPath"/> gave it.</param>
    /// <param name="passphrase">Null if the user chose to go on without the key.</param>
    public void Set(string keyPath, string? passphrase) => _answers[keyPath] = passphrase;

    /// <summary>Whether the user has answered for this key file. If so, <paramref name="passphrase"/> is null for a skipped one.</summary>
    public bool TryGet(string keyPath, out string? passphrase) => _answers.TryGetValue(keyPath, out passphrase);

    /// <summary>The passphrases given, without the skipped ones.</summary>
    public IEnumerable<string> Given => _answers.Values.OfType<string>();

    /// <summary>A copy the engine can clear once its connect is over, leaving the caller's for another try.</summary>
    public TypedKeyPassphrases Copy()
    {
        var copy = new TypedKeyPassphrases();
        foreach (var (path, passphrase) in _answers) copy.Set(path, passphrase);
        return copy;
    }

    public void Clear() => _answers.Clear();
}
