using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>
/// The <c>attach_*</c> methods (issues #77, #114–#116: PolyTerm.Cli's <c>polyterm attach</c>).
/// A person driving their own open session over the pipe, not an agent, so these methods never call
/// <see cref="Approval.McpApprovalCheck"/>, and this class isn't given one, just as typing in the session's tab isn't
/// gated. session_list gives the sessions to choose from, including those whose tab has been closed. A session has a
/// terminal or a framebuffer, never both: attach_start and attach_stop serve either, and the other methods are for one
/// of them.
/// </summary>
internal sealed class McpAttachTools(McpSessionTracker tracker)
{
    /// <summary>
    /// Claims exclusive attach on a session, as two writers would race on its input. A second
    /// <c>attach_start</c> for it fails until the first caller releases it via <see cref="AttachStop"/> or the
    /// session closes. A terminal session gives the last <c>backlog</c> lines and the buffer's line count, for
    /// the caller to show at once and then poll <see cref="AttachRead"/> for what arrives afterward. A
    /// framebuffer session gives a first frame, before polling <see cref="AttachFramebufferReadAsync"/>.
    /// </summary>
    public async Task<object> AttachStartAsync(JsonElement @params)
    {
        var sessionId = SessionIdParam.Get(@params);
        var id    = Guid.Parse(sessionId);
        var entry = tracker.GetEntry(sessionId);

        if (!tracker.TryAttach(id))
            throw new InvalidOperationException($"Session '{sessionId}' is already attached from another client.");

        try
        {
            if (entry.Session.Terminal is not null)
            {
                var backlog = @params.TryGetProperty("backlog", out var b) ? b.GetInt32() : 100;
                return new
                {
                    kind        = "terminal",
                    text        = string.Join('\n', entry.Buffer.GetRecentLines(backlog)),
                    total_lines = entry.Buffer.TotalLinesWritten,
                };
            }

            if (entry.Session.Framebuffer is not null || entry.Session.NativeHost is not null)
                return await RemoteDesktop.EncodeFramebufferOrThrowAsync(entry).ConfigureAwait(false);

            throw new InvalidOperationException("Session has neither a terminal nor a graphical desktop to attach to.");
        }
        catch
        {
            // Roll back the claim above — otherwise a session with no attachable capability would be
            // permanently unattachable after one failed attach_start call.
            tracker.Detach(id);
            throw;
        }
    }

    /// <summary>Releases the exclusive attach claimed by <see cref="AttachStartAsync"/>. A no-op (not an error) if the session was never attached, so a best-effort cleanup call can't itself fail.</summary>
    public object AttachStop(JsonElement @params)
    {
        var id = Guid.Parse(SessionIdParam.Get(@params));
        tracker.Detach(id);
        return new { ok = true };
    }

    /// <summary>
    /// Returns only the lines committed since <c>since</c> (a <c>total_lines</c> cursor from a prior
    /// <see cref="AttachStartAsync"/>/<see cref="AttachRead"/> response) — the incremental-tail counterpart
    /// to <see cref="McpTerminalTools.TerminalRead"/>'s fixed "last N lines" window, needed so an attach loop can poll
    /// without re-printing lines it already showed.
    /// </summary>
    public object AttachRead(JsonElement @params)
    {
        var sessionId = SessionIdParam.Get(@params);
        var since     = @params.GetProperty("since").GetInt64();

        var buffer = tracker.GetEntry(sessionId).Buffer;
        return new
        {
            text        = string.Join('\n', buffer.GetLinesSince(since)),
            total_lines = buffer.TotalLinesWritten,
        };
    }

    /// <summary>Sends raw input to an attached session's terminal — see this class's summary for why this bypasses <see cref="Approval.McpApprovalCheck"/>, unlike <see cref="McpTerminalTools.TerminalSendKeysAsync"/>.</summary>
    public async Task<object> AttachSendInputAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var data      = @params.GetProperty("data").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        await entry.Session.Terminal.SendInputAsync(Encoding.UTF8.GetBytes(data), ct).ConfigureAwait(false);
        entry.NoteKeys(data);
        return new { ok = true };
    }

    /// <summary>
    /// Returns only-on-change framebuffer polling for <c>polyterm attach</c>-style clients (issue #115):
    /// <c>{ changed: false, version }</c> with no encode cost at all when nothing changed since the
    /// caller's <c>since_version</c> cursor, otherwise a fresh frame via <see cref="RemoteDesktop.EncodeFramebufferOrThrowAsync"/>.
    /// <c>since_version &lt;= 0</c> always encodes (treated as "I have nothing yet", mirroring
    /// <c>attach_start</c> having just handed out a real version to a genuine first-time caller).
    /// </summary>
    public async Task<object> AttachFramebufferReadAsync(JsonElement @params)
    {
        var sessionId    = SessionIdParam.Get(@params);
        var sinceVersion = @params.TryGetProperty("since_version", out var s) ? s.GetInt64() : 0;

        var entry          = tracker.GetEntry(sessionId);
        var currentVersion = entry.FramebufferVersion.Value;

        if (sinceVersion > 0 && sinceVersion >= currentVersion)
            return new { changed = false, version = currentVersion };

        return await RemoteDesktop.EncodeFramebufferOrThrowAsync(entry).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one raw pointer event to an attached framebuffer session — see this class's summary
    /// for why this bypasses <see cref="Approval.McpApprovalCheck"/>, unlike the gated
    /// <see cref="McpFramebufferTools.FramebufferClickAsync"/>. Deliberately does NOT send an implicit press+release pair
    /// like the gated click tool does: a human dragging or holding a button needs the two edges
    /// independently timed by their own input loop, not collapsed into one call.
    /// </summary>
    public async Task<object> AttachFramebufferSendPointerAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var x      = @params.GetProperty("x").GetInt32();
        var y      = @params.GetProperty("y").GetInt32();
        var button = @params.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
        var kind   = @params.GetProperty("kind").GetString()!; // "press" | "release" | "move"

        var entry = tracker.GetEntry(sessionId);
        var pointerButton = RemoteDesktop.ParseButton(button, allowNone: true);
        var eventKind = kind.ToLowerInvariant() switch
        {
            "press"   => PointerEventKind.Press,
            "release" => PointerEventKind.Release,
            "move"    => PointerEventKind.Move,
            _ => throw new InvalidOperationException($"Unknown pointer event kind '{kind}' — expected press, release, or move."),
        };
        // A release still goes through, or the channel would think the button is held once it has reconnected.
        if (eventKind != PointerEventKind.Release) RemoteDesktop.ThrowIfReconnecting(entry);

        await RemoteDesktop.SendPointerToSessionAsync(entry, x, y, pointerButton, eventKind, ct).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>Sends one raw key event to an attached framebuffer session — same bypass-the-gate rationale as <see cref="AttachFramebufferSendPointerAsync"/>, one event per call rather than the gated <see cref="McpFramebufferTools.FramebufferKeyAsync"/>'s implicit press+release pair.</summary>
    public async Task<object> AttachFramebufferSendKeyAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var keySymbol = @params.GetProperty("keysym").GetString()!;
        var kind      = @params.GetProperty("kind").GetString()!; // "press" | "release"

        var entry = tracker.GetEntry(sessionId);
        var eventKind = kind.ToLowerInvariant() switch
        {
            "press"   => KeyEventKind.Press,
            "release" => KeyEventKind.Release,
            _ => throw new InvalidOperationException($"Unknown key event kind '{kind}' — expected press or release."),
        };
        if (eventKind != KeyEventKind.Release) RemoteDesktop.ThrowIfReconnecting(entry);

        await RemoteDesktop.SendKeyToSessionAsync(entry, keySymbol, eventKind, ct).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>Resizes an attached framebuffer session's remote desktop — same bypass-the-gate rationale as the other attach_framebuffer_* methods; identical dispatch to the gated <see cref="McpFramebufferTools.FramebufferResizeAsync"/> via the shared <see cref="RemoteDesktop.ResizeSessionAsync"/> helper.</summary>
    public async Task<object> AttachFramebufferResizeAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var width     = @params.GetProperty("width").GetInt32();
        var height    = @params.GetProperty("height").GetInt32();

        await RemoteDesktop.ResizeSessionAsync(tracker.GetEntry(sessionId), width, height, ct).ConfigureAwait(false);
        return new { ok = true, sent = true, width, height };
    }
}
