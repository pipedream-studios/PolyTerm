using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Incoming;
using MarcusW.VncClient.Protocol.MessageTypes;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// Replaces <see cref="ServerCutTextMessageType"/> from <c>MarcusW.VncClient</c> (issue #393):
/// raises the remote size limit from 256 KiB to <see cref="VncClipboard.MaxRemoteBytes"/> (16 MiB,
/// matching RDP) and rejects invalid lengths above <see cref="int.MaxValue"/> instead of casting
/// <c>uint</c> to a negative <c>int</c> on the skip path.
/// </summary>
internal sealed class VncServerCutTextMessageType : IIncomingMessageType
{
    private const int HeaderSize = 7; // 3 padding bytes + 4-byte big-endian length
    private const int ChunkSize = 8192;

    private readonly RfbConnectionContext _context;

    // Deliberately the library message type's category: the app's VNC log filters (issue #343) match on it.
    private readonly ILogger<ServerCutTextMessageType> _logger;

    public byte Id => (byte)WellKnownIncomingMessageType.ServerCutText;

    public string Name => "ServerCutText";

    public bool IsStandardMessageType => true;

    public VncServerCutTextMessageType(RfbConnectionContext context)
    {
        _context = context;
        _logger = context.Connection.LoggerFactory.CreateLogger<ServerCutTextMessageType>();
    }

    public void ReadMessage(ITransport transport, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stream = transport.Stream;
        Span<byte> header = stackalloc byte[HeaderSize];
        ReadExact(stream, header, cancellationToken);

        var textLength = BinaryPrimitives.ReadUInt32BigEndian(header[3..]);
        if (textLength > int.MaxValue)
            throw new UnexpectedDataException($"Server sent an invalid ServerCutText length ({textLength}).");

        var byteCount = (int)textLength;
        if (byteCount == 0)
            return;

        var outputHandler = _context.Connection.OutputHandler;
        if (byteCount > VncClipboard.MaxRemoteBytes)
        {
            _logger.LogWarning("VNC clipboard: ignored {Bytes} bytes from the remote, over the {Limit} byte limit.",
                byteCount, VncClipboard.MaxRemoteBytes);
            SkipExact(stream, byteCount, cancellationToken);
            return;
        }

        if (outputHandler is null)
        {
            SkipExact(stream, byteCount, cancellationToken);
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            ReadExact(stream, buffer.AsSpan(0, byteCount), cancellationToken);
            var text = Encoding.Latin1.GetString(buffer, 0, byteCount);
            // Length only — clipboard text is often a password.
            _logger.LogDebug("VNC clipboard: received {Length} bytes of server cut text.", byteCount);
            outputHandler.HandleServerClipboardUpdate(text);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void ReadExact(Stream stream, Span<byte> destination, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(destination[offset..]);
            if (read == 0)
                throw new UnexpectedEndOfStreamException("Stream reached its end while reading ServerCutText.");
            offset += read;
        }
    }

    private static void SkipExact(Stream stream, int count, CancellationToken cancellationToken)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(Math.Min(ChunkSize, count));
        try
        {
            var remaining = count;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = Math.Min(remaining, scratch.Length);
                var read = stream.Read(scratch, 0, toRead);
                if (read == 0)
                    throw new UnexpectedEndOfStreamException("Stream reached its end while skipping ServerCutText.");
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
        }
    }
}
