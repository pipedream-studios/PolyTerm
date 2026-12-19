using System.Globalization;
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

    /// <summary>A tooltip for <see cref="Label"/>, or null.</summary>
    public string? Help { get; init; }

    /// <summary>Turns a value found at <see cref="LegacyName"/> into the one to keep, or null to ignore it.</summary>
    public abstract JsonElement? ReadLegacy(JsonElement value);

    /// <summary>The saved value as Vault Provider shows it.</summary>
    public abstract string Format(AppSettings settings);

    /// <summary>Stores what was typed in Vault Provider, or leaves the setting as it was if that isn't a value.</summary>
    public abstract void Store(AppSettings settings, string? text);
}

/// <summary>Reads what a user typed for a setting; false if it isn't a value.</summary>
internal delegate bool VaultSettingParser<T>(string text, out T value);

/// <inheritdoc />
internal sealed class VaultSetting<T>(string vaultId, string key, Func<T> defaultValue) : VaultSetting(vaultId, key)
{
    public Func<T> DefaultValue { get; } = defaultValue;

    /// <summary>How what's typed is read. Needed with a <see cref="VaultSetting.Label"/>.</summary>
    public VaultSettingParser<T>? Parser { get; init; }

    public bool TryParse(string? text, out T value)
    {
        if (text is not null && Parser is not null) return Parser(text, out value);
        value = default!;
        return false;
    }

    public override string Format(AppSettings settings) =>
        Convert.ToString(settings.Get(this), CultureInfo.InvariantCulture) ?? "";

    public override void Store(AppSettings settings, string? text)
    {
        if (TryParse(text, out var value)) settings.Set(this, value);
    }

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
