using System.Globalization;
using System.Text.Json;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>The <c>framebuffer_*</c> tools, for an agent to see and use a <see cref="RemoteDesktop"/> (RDP/VNC via MCP — spec §4.7's Tools/FramebufferTools.cs).</summary>
internal sealed class McpFramebufferTools(McpSessionTracker tracker, McpApprovalCheck approvals)
{
    /// <summary>
    /// One-shot MCP tool: captures and returns a framebuffer session's current frame right now.
    /// </summary>
    public async Task<object> FramebufferScreenshotAsync(JsonElement @params)
    {
        var sessionId = SessionIdParam.Get(@params);
        var entry = tracker.GetEntry(sessionId);
        RemoteDesktop.ThrowIfReconnecting(entry);
        return await RemoteDesktop.EncodeFramebufferOrThrowAsync(entry).ConfigureAwait(false);
    }

    public async Task<object> FramebufferClickAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var x      = @params.GetProperty("x").GetInt32();
        var y      = @params.GetProperty("y").GetInt32();
        var button = @params.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";

        var entry = tracker.GetEntry(sessionId);
        var approval = await GateFramebufferInputAsync(McpAction.FramebufferClick, entry, $"click ({button}) at ({x}, {y})", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        var pointerButton = RemoteDesktop.ParseButton(button, allowNone: false);

        // Keep Press+Release paired under shutdownCt so cancellation never leaves a button held down.
        await RemoteDesktop.SendPointerToSessionAsync(entry, x, y, pointerButton, PointerEventKind.Press, shutdownCt).ConfigureAwait(false);
        await RemoteDesktop.SendPointerToSessionAsync(entry, x, y, pointerButton, PointerEventKind.Release, shutdownCt).ConfigureAwait(false);

        return new { ok = true, approval = approval.ToResponse() };
    }

    public async Task<object> FramebufferTypeAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var text      = @params.GetProperty("text").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        var approval = await GateFramebufferInputAsync(McpAction.FramebufferType, entry, $"type {PromptText.OnOneLine(text)}", callCt).ConfigureAwait(false);

        foreach (var c in text)
        {
            callCt.ThrowIfCancellationRequested();
            RemoteDesktop.ThrowIfReconnecting(entry);

            if (entry.Session.Framebuffer is { } vnc)
            {
                // Latin-1 range maps directly to the character's code point; beyond that the X11
                // Unicode keysym convention is 0x01000000 + code point (X11 keysymdef.h spec) — same
                // conversion PolyTerm.App.Surfaces/Framebuffer/FramebufferSurface.cs uses for real
                // keyboard input, so an agent's typed text behaves identically to a human typing it.
                var symbol = ((int)(c <= 0xFF ? c : 0x01000000 + c)).ToString(CultureInfo.InvariantCulture);
                await vnc.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Press }, shutdownCt).ConfigureAwait(false);
                await vnc.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Release }, shutdownCt).ConfigureAwait(false);
            }
            else if (entry.Session.NativeHost is { } native)
            {
                // A native host takes a one-character KeySymbol as text, which has no release event.
                await native.SendKeyAsync(new KeyEvent { KeySymbol = c.ToString(), Kind = KeyEventKind.Press }, shutdownCt).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
            }
        }

        return new { ok = true, chars_sent = text.Length, approval = approval.ToResponse() };
    }

    public async Task<object> FramebufferKeyAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var key       = @params.GetProperty("key").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        var approval = await GateFramebufferInputAsync(McpAction.FramebufferKey, entry, $"press {key}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        // Keep Press+Release paired under shutdownCt so cancellation never leaves a key stuck down.
        await RemoteDesktop.SendKeyToSessionAsync(entry, key, KeyEventKind.Press, shutdownCt).ConfigureAwait(false);
        await RemoteDesktop.SendKeyToSessionAsync(entry, key, KeyEventKind.Release, shutdownCt).ConfigureAwait(false);

        return new { ok = true, approval = approval.ToResponse() };
    }

    /// <summary>
    /// Gate-checks input for a remote desktop. Refuses while the session is reconnecting, both before asking anyone
    /// to approve it and after, as the connection can drop while the question is open.
    /// </summary>
    private async Task<ApprovalDecision> GateFramebufferInputAsync(McpAction action, SessionEntry entry, string detail, CancellationToken ct)
    {
        RemoteDesktop.ThrowIfReconnecting(entry);
        var approval = await approvals.CheckAsync(action, entry, detail, ct).ConfigureAwait(false);
        RemoteDesktop.ThrowIfReconnecting(entry);
        return approval;
    }

    public async Task<object> FramebufferResizeAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var width     = @params.GetProperty("width").GetInt32();
        var height    = @params.GetProperty("height").GetInt32();

        var entry = tracker.GetEntry(sessionId);
        var approval = await approvals.CheckAsync(McpAction.FramebufferResize, entry, $"resize to {width}x{height}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await RemoteDesktop.ResizeSessionAsync(entry, width, height, shutdownCt).ConfigureAwait(false);
        return new { ok = true, sent = true, width, height, approval = approval.ToResponse() };
    }
}
