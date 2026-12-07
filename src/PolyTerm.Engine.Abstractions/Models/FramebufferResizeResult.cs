namespace PolyTerm.Engine;

/// <summary>
/// Outcome of <see cref="IFramebufferChannel.ResizeAsync"/>. Channels return a result instead of
/// throwing on unsupported protocols or servers so passive UI callers (such as
/// <c>FramebufferSurface.OnSizeChanged</c>) can ignore it, while interactive callers (MCP
/// <c>framebuffer_resize</c>, CLI <c>attach --resize</c>) can report honestly whether a resize
/// request was sent or fail clearly with <see cref="Reason"/>.
/// </summary>
public readonly record struct FramebufferResizeResult(bool Sent, string? Reason = null)
{
    /// <summary>A resize request was queued or sent to the remote desktop.</summary>
    public static FramebufferResizeResult RequestSent { get; } = new(true);

    /// <summary>No resize request was sent, for the given human-readable <paramref name="reason"/>.</summary>
    public static FramebufferResizeResult NotSent(string reason) => new(false, reason);
}
