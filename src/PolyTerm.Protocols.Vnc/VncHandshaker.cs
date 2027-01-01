using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Services;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// The library's handshake, reporting why it failed. While it reconnects, the library only logs that (issue #916).
/// </summary>
internal sealed class VncHandshaker(IRfbHandshaker inner, Action<Exception> failed) : IRfbHandshaker
{
    public async Task<ITransport?> DoHandshakeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await inner.DoHandshakeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failed(ex);
            throw;
        }
    }
}
