using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// One VNC session's text clipboard: converts between <see cref="ClipboardPayload"/> and RFB's
/// <c>ClientCutText</c>/<c>ServerCutText</c> wire format (ISO-8859-1, LF line endings) and decides
/// what is worth passing on in each direction (issue #393). Mirrors <c>RdpClipboard</c> so the
/// conversion and echo rules are testable without a live VNC server.
/// </summary>
/// <remarks>
/// Text matching the last text exchanged in either direction is dropped. Sending the remote its own
/// text back would overwrite any richer format held there with plain text, and servers that echo
/// <c>ClientCutText</c> back as <c>ServerCutText</c> would otherwise clobber the local clipboard
/// (including replacing non-Latin-1 characters with <c>'?'</c> after a Latin-1 round-trip).
/// </remarks>
internal sealed class VncClipboard
{
    /// <summary>The most remote clipboard data that is accepted (16 MiB, matching RDP). It comes from the server, so it is untrusted.</summary>
    internal const int MaxRemoteBytes = 16 * 1024 * 1024;

    public const string ShareSettingKey = "shareClipboard";

    /// <summary>
    /// Whether a profile shares the clipboard (issues #390, #393). On unless it is explicitly
    /// <c>false</c>, so profiles saved before the option existed share it too.
    /// </summary>
    public static bool IsShared(IReadOnlyDictionary<string, JsonElement> settings) =>
        !(settings.TryGetValue(ShareSettingKey, out var value) && value.ValueKind == JsonValueKind.False);

    private readonly string _localNewLine;
    private readonly object _lock = new();

    /// <summary>The last text sent or received, normalised to LF line endings and Latin-1 wire form.</summary>
    private string? _lastExchanged;

    public VncClipboard() : this(Environment.NewLine) { }

    internal VncClipboard(string localNewLine) => _localNewLine = localNewLine;

    /// <summary>The ISO-8859-1 bytes to send in a <c>ClientCutText</c> message, or <see langword="null"/> if there is nothing new to send.</summary>
    public byte[]? PrepareToSend(ClipboardPayload payload)
    {
        if (!string.Equals(payload.MimeType, "text/plain", StringComparison.OrdinalIgnoreCase))
            return null;

        var normalized = Normalize(payload.Text);
        if (normalized.Length == 0)
            return null;

        var bytes = Encoding.Latin1.GetBytes(normalized);
        // Remember the Latin-1 wire form so an echo back from the server matches even when
        // non-Latin-1 characters were substituted with '?'.
        var wireText = Encoding.Latin1.GetString(bytes);
        return Remember(wireText) ? bytes : null;
    }

    /// <summary>The payload to raise for text received from <c>ServerCutText</c>, or <see langword="null"/> if there is nothing new in it.</summary>
    public ClipboardPayload? Receive(string text)
    {
        if (text.Length == 0 || text.Length > MaxRemoteBytes)
            return null;

        var normalized = Normalize(text);
        return Remember(normalized)
            ? new ClipboardPayload { Text = normalized.Replace("\n", _localNewLine, StringComparison.Ordinal) }
            : null;
    }

    /// <summary>Records <paramref name="text"/> as exchanged. False if it is empty or was the last one already.</summary>
    private bool Remember(string text)
    {
        lock (_lock)
        {
            // Empty means there is nothing to share, not that the other side should be wiped.
            if (text.Length == 0 || text == _lastExchanged)
                return false;
            _lastExchanged = text;
            return true;
        }
    }

    /// <summary>Turns CRLF into LF, which is the line ending RFB specifies for cut text.</summary>
    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
