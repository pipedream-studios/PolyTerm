using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>What to draw for a protocol (issue #451): its icon set ID, and the glyph to show if no set has that ID.</summary>
/// <param name="IconId">The ID in an icon set, such as <c>protocol.ssh</c>.</param>
/// <param name="Glyph">The protocol's own glyph.</param>
public sealed record ProtocolIcon(string IconId, string Glyph)
{
    /// <summary>The glyph for a protocol that nothing describes.</summary>
    private const string UnknownGlyph = "🖥";

    /// <summary>
    /// The icon of <paramref name="descriptor"/>. Without one (an unregistered protocol ID), a set can still
    /// know <paramref name="protocolId"/>; otherwise the generic desktop glyph shows.
    /// </summary>
    public static ProtocolIcon For(string protocolId, IProtocolDescriptor? descriptor = null) => descriptor is null
        ? new($"protocol.{protocolId}", UnknownGlyph)
        : new(descriptor.IconId, descriptor.Icon);
}
