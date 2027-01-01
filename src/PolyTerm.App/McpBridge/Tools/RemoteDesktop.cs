using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>
/// A session's remote desktop, for the <c>framebuffer_*</c> tools and <c>polyterm attach</c> alike: its picture, its
/// input and its size.
/// Capability-scoped, not protocol-scoped (design rule 2): every method below checks
/// Session.Framebuffer (VNC) then Session.NativeHost (RDP) and works the same way regardless of
/// which one a session actually has — a new graphical-desktop protocol gets these for free the
/// same way <see cref="McpTerminalTools"/> already works for any Terminal-capable session.
/// </summary>
internal static class RemoteDesktop
{
    /// <summary>
    /// Captures and PNG-encodes a framebuffer session's current frame, for <c>framebuffer_screenshot</c>,
    /// <c>attach_start</c> and <c>attach_framebuffer_read</c>. Only the attach callers use <c>kind</c> and
    /// <c>version</c> (<see cref="FramebufferVersionTracker"/>).
    /// </summary>
    public static async Task<object> EncodeFramebufferOrThrowAsync(SessionEntry entry)
    {
        if (entry.Session.Framebuffer is { } vnc)
        {
            var pixels = vnc.CaptureSnapshot()
                ?? throw new InvalidOperationException("No framebuffer data received from the server yet.");
            var bgra = vnc.Format switch
            {
                FramebufferFormat.Rgba32 => false,
                FramebufferFormat.Bgra32 => true,
                _ => throw new InvalidOperationException($"Screenshot not supported for framebuffer format {vnc.Format}."),
            };
            var base64 = await EncodePngBase64Async(pixels, vnc.Width, vnc.Height, bgra).ConfigureAwait(false);
            return new { kind = "framebuffer", image_base64 = base64, width = vnc.Width, height = vnc.Height, format = vnc.Format.ToString(), version = entry.FramebufferVersion.Value };
        }

        if (entry.Session.NativeHost is { } native)
        {
            var snapshot = native.CaptureSnapshot()
                ?? throw new InvalidOperationException("Native window isn't ready yet, or capture failed.");
            var base64 = await EncodePngBase64Async(snapshot.Data, snapshot.Width, snapshot.Height, bgra: true).ConfigureAwait(false);
            // Always 0: nothing bumps FramebufferVersion for a NativeHost-only session (no
            // RegionUpdated-equivalent event exists on that interface) — unimplemented by any real
            // protocol today, so attach_framebuffer_read would report changed:true on every poll
            // against a hypothetical future native-host session. Not a bug, just not yet meaningful.
            return new { kind = "framebuffer", image_base64 = base64, width = snapshot.Width, height = snapshot.Height, format = "Bgra32", version = entry.FramebufferVersion.Value };
        }

        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    /// <summary>
    /// Encodes raw row-major pixel bytes as a base64 PNG via Avalonia's own <see cref="WriteableBitmap"/>
    /// (backed by Skia, already a dependency — no separate imaging package needed). Runs on the
    /// Avalonia UI thread defensively: <see cref="McpBridgeService"/>'s request handling runs on a
    /// background task, and while WriteableBitmap construction/Save aren't documented as UI-thread-only,
    /// every other Avalonia bitmap/rendering call in this codebase is marshalled there, so this matches
    /// that same discipline rather than assuming otherwise.
    /// </summary>
    private static async Task<string> EncodePngBase64Async(byte[] pixels, int width, int height, bool bgra) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888, AlphaFormat.Unpremul);

            using (var fb = bitmap.Lock())
            {
                var stride = width * 4;
                for (var row = 0; row < height; row++)
                    Marshal.Copy(pixels, row * stride, fb.Address + row * fb.RowBytes, stride);
            }

            using var ms = new MemoryStream();
            bitmap.Save(ms, PngBitmapEncoderOptions.Default);
            return Convert.ToBase64String(ms.ToArray());
        });

    /// <summary>Until a remote desktop has reconnected, its picture is an old one and input sent to it is dropped (issue #900).</summary>
    public static void ThrowIfReconnecting(SessionEntry entry)
    {
        if (entry.Session.State == SessionState.Reconnecting)
            throw new InvalidOperationException("The connection was lost and PolyTerm is reconnecting. Try again when session_list shows the session as Connected.");
    }

    public static PointerButton ParseButton(string button, bool allowNone) => button.ToLowerInvariant() switch
    {
        "left"                => PointerButton.Left,
        "right"               => PointerButton.Right,
        "middle"              => PointerButton.Middle,
        "none" when allowNone => PointerButton.None,
        _ => throw new InvalidOperationException(
            $"Unknown button '{button}' — expected {(allowNone ? "left, right, middle, or none" : "left, right, or middle")}."),
    };

    public static ValueTask SendPointerToSessionAsync(SessionEntry entry, int x, int y, PointerButton button, PointerEventKind kind, CancellationToken ct)
    {
        var e = new PointerEvent { X = x, Y = y, Button = button, Kind = kind };
        if (entry.Session.Framebuffer is { } vnc) return vnc.SendPointerAsync(e, ct);
        if (entry.Session.NativeHost is { } native) return native.SendPointerAsync(e, ct);
        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    public static ValueTask SendKeyToSessionAsync(SessionEntry entry, string keySymbol, KeyEventKind kind, CancellationToken ct)
    {
        var e = new KeyEvent { KeySymbol = keySymbol, Kind = kind };
        if (entry.Session.Framebuffer is { } vnc) return vnc.SendKeyAsync(e, ct);
        if (entry.Session.NativeHost is { } native) return native.SendKeyAsync(e, ct);
        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    /// <summary>Shared resize dispatch for the gated <see cref="McpFramebufferTools.FramebufferResizeAsync"/> MCP tool and the ungated <see cref="McpAttachTools.AttachFramebufferResizeAsync"/> attach method (issue #115) — one place for the Framebuffer/NativeHost capability branch.</summary>
    public static async Task ResizeSessionAsync(SessionEntry entry, int width, int height, CancellationToken ct)
    {
        if (width < 1 || height < 1)
            throw new InvalidOperationException($"Invalid desktop size {width}x{height} — width and height must be positive integers.");

        if (entry.Session.Framebuffer is { } framebuffer)
        {
            var result = await framebuffer.ResizeAsync(width, height, ct).ConfigureAwait(false);
            if (!result.Sent)
                throw new InvalidOperationException(result.Reason ?? "The session could not be resized.");
        }
        else if (entry.Session.NativeHost is { } native)
        {
            await native.ResizeAsync(width, height, ct).ConfigureAwait(false);
            if (native.SupportsLiveResize == false)
                throw new InvalidOperationException("The remote session does not support dynamic desktop resizing.");
        }
        else
        {
            throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
        }
    }
}
