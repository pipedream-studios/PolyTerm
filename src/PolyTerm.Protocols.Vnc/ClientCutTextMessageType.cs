using System.Buffers;
using System.Buffers.Binary;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.MessageTypes;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// Outgoing RFB <c>ClientCutText</c> (message type 6, RFC 6143 §7.5.6) — not implemented by
/// <c>MarcusW.VncClient</c> 1.0.0-alpha4 (issue #393).
/// </summary>
internal sealed class ClientCutTextMessageType : IOutgoingMessageType
{
    private const int HeaderSize = 8;
    private const int SingleWriteThreshold = 16 * 1024;
    private const int ChunkSize = 16 * 1024;

    public byte Id => (byte)WellKnownOutgoingMessageType.ClientCutText;

    public string Name => "ClientCutText";

    public bool IsStandardMessageType => true;

    public void WriteToTransport(IOutgoingMessage<IOutgoingMessageType> message, ITransport transport, CancellationToken cancellationToken = default)
    {
        if (message is not ClientCutTextMessage cutText)
            throw new ArgumentException($"Message is not a {nameof(ClientCutTextMessage)}.", nameof(message));

        cancellationToken.ThrowIfCancellationRequested();

        var data = cutText.TextBytes.Span;
        var stream = transport.Stream;

        if (data.Length <= SingleWriteThreshold)
        {
            var totalLength = HeaderSize + data.Length;
            var rented = ArrayPool<byte>.Shared.Rent(totalLength);
            try
            {
                WriteHeader(rented.AsSpan(0, HeaderSize), (uint)data.Length);
                data.CopyTo(rented.AsSpan(HeaderSize));
                stream.Write(rented, 0, totalLength);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
            return;
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        WriteHeader(header, (uint)data.Length);
        stream.Write(header);

        var offset = 0;
        while (offset < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(ChunkSize, data.Length - offset);
            stream.Write(data.Slice(offset, count));
            offset += count;
        }
    }

    private void WriteHeader(Span<byte> header, uint length)
    {
        header[0] = Id;
        header[1] = 0;
        header[2] = 0;
        header[3] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], length);
    }
}

/// <summary>Outgoing RFB <c>ClientCutText</c> message carrying ISO-8859-1 bytes.</summary>
internal sealed class ClientCutTextMessage : IOutgoingMessage<ClientCutTextMessageType>
{
    public ReadOnlyMemory<byte> TextBytes { get; }

    public ClientCutTextMessage(ReadOnlyMemory<byte> textBytes) => TextBytes = textBytes;

    // Length only: RfbMessageSender logs this at Debug, and clipboard text is often a password.
    public string? GetParametersOverview() => $"Length: {TextBytes.Length}";
}
