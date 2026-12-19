using System.Text.Json;

namespace PolyTerm.App.Actions;

/// <summary>
/// One item in a saved or built-in toolbar layout (issues #453 and #530): a plain action ID,
/// <see cref="ToolbarLayout.Separator"/>, <see cref="ToolbarLayout.Spacer"/>, or a parameterised action with its
/// saved <see cref="Parameter"/> value, optional fallback <see cref="Label"/> and any unknown JSON keys from a newer build.
/// </summary>
public sealed class ToolbarItem : IEquatable<ToolbarItem>
{
    public string Id { get; }

    /// <summary>The saved parameter value for a parameterised action (e.g. connection or macro GUID), or null for plain items.</summary>
    public string? Parameter { get; }

    /// <summary>Optional cached label so a button whose target was deleted still says what it pointed to.</summary>
    public string? Label { get; }

    /// <summary>Unknown properties preserved from a JSON object item (key -> raw JSON text), or null if none.</summary>
    public IReadOnlyDictionary<string, string>? Extra { get; }

    public bool IsSeparator => Id == ToolbarLayout.Separator && Parameter is null && Extra is null;
    public bool IsSpacer => Id == ToolbarLayout.Spacer && Parameter is null && Extra is null;
    public bool IsParameterised => Parameter is not null;

    /// <summary>True when this item can be written as a plain JSON string (no parameter and no extra keys).</summary>
    public bool IsPlainString => Parameter is null && string.IsNullOrEmpty(Label) && (Extra is null || Extra.Count == 0);

    public ToolbarItem(
        string id,
        string? parameter = null,
        string? label = null,
        IReadOnlyDictionary<string, string>? extra = null)
    {
        Id = id;
        Parameter = parameter;
        Label = string.IsNullOrWhiteSpace(label) ? null : label;
        Extra = extra is { Count: > 0 } ? new Dictionary<string, string>(extra, StringComparer.Ordinal) : null;
    }

    public static implicit operator ToolbarItem(string id) => new(id);

    /// <summary>Identity key for deduplicating buttons on a toolbar: <c>(Id, Parameter)</c>.</summary>
    public (string Id, string? Parameter) IdentityKey => (Id, Parameter);

    public bool Equals(ToolbarItem? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        if (!string.Equals(Id, other.Id, StringComparison.Ordinal)
            || !string.Equals(Parameter, other.Parameter, StringComparison.Ordinal)
            || !string.Equals(Label, other.Label, StringComparison.Ordinal))
            return false;

        if (Extra is null && other.Extra is null) return true;
        if (Extra is null || other.Extra is null || Extra.Count != other.Extra.Count) return false;
        foreach (var (k, v) in Extra)
        {
            if (!other.Extra.TryGetValue(k, out var ov) || !string.Equals(v, ov, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ToolbarItem);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Id, StringComparer.Ordinal);
        hc.Add(Parameter, StringComparer.Ordinal);
        hc.Add(Label, StringComparer.Ordinal);
        if (Extra is not null)
        {
            foreach (var (k, v) in Extra.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                hc.Add(k, StringComparer.Ordinal);
                hc.Add(v, StringComparer.Ordinal);
            }
        }
        return hc.ToHashCode();
    }

    public override string ToString() => Parameter is null ? Id : $"{Id}({Parameter})";
}
