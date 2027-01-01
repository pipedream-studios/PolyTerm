using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Incoming;
using MarcusW.VncClient.Protocol.MessageTypes;
using MarcusW.VncClient.Protocol.Services;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// The library's default RFB implementation with its two background threads replaced (issue #374)
/// and bidirectional text clipboard message types wired in (issue #393). Every connection must use
/// this: with the library's own threads, closing it crashes or hangs.
/// </summary>
internal sealed class VncProtocolImplementation : DefaultImplementation
{
    public VncProtocolImplementation()
        : base(GetDefaultSecurityTypes, GetVncMessageTypes, GetDefaultEncodingTypes)
    {
    }

    /// <summary>For tests that need a message type of their own to reach the send or receive loop.</summary>
    internal VncProtocolImplementation(MessageTypesCollectionBuilderDelegate messageTypes)
        : base(GetDefaultSecurityTypes, messageTypes, GetDefaultEncodingTypes)
    {
    }

    internal static IEnumerable<IMessageType> GetVncMessageTypes(RfbConnectionContext context)
    {
        foreach (var messageType in GetDefaultMessageTypes(context))
        {
            if (messageType is ServerCutTextMessageType)
                yield return new VncServerCutTextMessageType(context);
            else
                yield return messageType;
        }

        yield return new ClientCutTextMessageType();
    }

    /// <summary>Told why a handshake failed, for the first connection and every reconnect (issue #916).</summary>
    public Action<Exception>? HandshakeFailed { get; init; }

    public override IRfbHandshaker CreateRfbHandshaker(RfbConnectionContext context)
    {
        var handshaker = base.CreateRfbHandshaker(context);
        return HandshakeFailed is { } failed ? new VncHandshaker(handshaker, failed) : handshaker;
    }

    public override IRfbMessageReceiver CreateMessageReceiver(RfbConnectionContext context) => new VncMessageReceiver(context);

    public override IRfbMessageSender CreateMessageSender(RfbConnectionContext context) => new VncMessageSender(context);
}
