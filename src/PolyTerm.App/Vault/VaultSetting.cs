using System.Text.Json;

namespace PolyTerm.App.Vault;

/// <summary>One value a vault keeps in settings, at <c>vaults.&lt;vault id&gt;.&lt;key&gt;</c>.</summary>
internal abstract class VaultSetting
{
    protected VaultSetting(string vaultId, string key)
    {
        VaultId = vaultId;
        Key = key;
    }

    public string VaultId { get; }

    public string Key { get; }

    /// <summary>What Vault Provider calls it, or null for something PolyTerm keeps and doesn't offer to edit.</summary>
    public string? Label { get; init; }

    /// <summary>
    /// The top-level property that held this before vaults had their own settings (issue #644). Read when the new
    /// place has no value, and still written, so an older build keeps working.
    /// </summary>
    public string? LegacyName { get; init; }

    /// <summary>Turns a value found at <see cref="LegacyName"/> into the one to keep, or null to ignore it.</summary>
    public abstract JsonElement? ReadLegacy(JsonElement value);
}

/// <inheritdoc />
internal sealed class VaultSetting<T>(string vaultId, string key, Func<T> defaultValue) : VaultSetting(vaultId, key)
{
    public Func<T> DefaultValue { get; } = defaultValue;

    /// <summary>True when the first default read is kept, for a value that's generated once.</summary>
    public bool KeepsDefault { get; init; }

    /// <summary>Changes a value an older build saved.</summary>
    public Func<T, T>? Upgrade { get; init; }

    public override JsonElement? ReadLegacy(JsonElement value) =>
        TryRead(value, out var read) ? JsonSerializer.SerializeToElement(Upgrade is null ? read : Upgrade(read)) : null;

    /// <summary>False for null, or a value of the wrong type.</summary>
    internal static bool TryRead(JsonElement element, out T value)
    {
        try
        {
            value = element.Deserialize<T>()!;
            return value is not null;
        }
        catch (JsonException)
        {
            value = default!;
            return false;
        }
    }
}
