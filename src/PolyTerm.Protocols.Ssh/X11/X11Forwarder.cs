using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Messages.Connection;

namespace PolyTerm.Protocols.Ssh.X11;

/// <summary>
/// Bridges inbound "x11" SSH channels (opened by the server whenever a remote X client — e.g. an
/// app the user ran on the SSH host — connects to the forwarded <c>DISPLAY</c>) to the local X server.
/// Built on <see cref="Session"/>'s public events for each kind of message, because SSH.NET's nearest
/// channel class, <c>ChannelForwardedTcpip</c>, can't connect to a Unix socket, which is all many Linux
/// and macOS X servers listen on.
/// </summary>
/// <remarks>
/// <see cref="SshSession"/> sends the remote host a made-up xauth cookie, so that it never sees the real
/// one. If the first packet of an inbound connection has that cookie, it's swapped for the real local one
/// (<see cref="XauthCookieStore"/>, <see cref="X11ConnectionSetupRewriter"/>), as <c>ssh -X</c> does. With
/// no real cookie to be found, as with many Windows X servers, packets are forwarded unchanged.
/// </remarks>
internal sealed class X11Forwarder : IDisposable
{
    // In effect unlimited, like SSH.NET's own InitialLocalWindowSize, so it practically never needs topping up.
    private const uint LocalWindowSize = int.MaxValue;
    private const uint LocalPacketSize = 65536;

    private readonly Session _session;
    private readonly ILogger _logger;
    private readonly X11DisplayEndpoint _display;
    private readonly byte[] _fakeCookie;
    private readonly byte[]? _realCookie;
    private readonly Dictionary<uint, Bridge> _bridges = [];
    private readonly object _bridgesLock = new();
    private bool _started;
    private bool _disposed;

    /// <param name="fakeCookie">The same disposable cookie <see cref="SshSession"/> sent to the remote host in its x11-req — needed here to recognize it in each inbound connection's first packet.</param>
    public X11Forwarder(Session session, ILogger logger, X11DisplayEndpoint display, byte[] fakeCookie)
    {
        _session    = session;
        _logger     = logger;
        _display    = display;
        _fakeCookie = fakeCookie;
        _realCookie = XauthCookieStore.TryReadCookie(display.DisplayNumber);
        if (_realCookie is null)
            _logger.LogDebug("No local Xauthority cookie found for display {Display} — inbound X11 connections will be forwarded without cookie substitution.", display.DisplayNumber);
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        // SSH.NET refuses a message type it hasn't been told to expect, and doesn't expect a server to open
        // channels. Without this, the first remote X client would end the whole SSH session with "Message
        // type 90 is not valid in the current context".
        _session.RegisterMessage("SSH_MSG_CHANNEL_OPEN");

        _session.ChannelOpenReceived         += OnChannelOpenReceived;
        _session.ChannelDataReceived         += OnChannelDataReceived;
        _session.ChannelWindowAdjustReceived += OnChannelWindowAdjustReceived;
        _session.ChannelEofReceived          += OnChannelEofReceived;
        _session.ChannelCloseReceived        += OnChannelCloseReceived;
    }

    private void OnChannelOpenReceived(object? sender, MessageEventArgs<ChannelOpenMessage> e)
    {
        var msg = e.Message;
        if (System.Text.Encoding.ASCII.GetString(msg.ChannelType) != "x11") return; // not ours — leave it alone

        Socket socket;
        try
        {
            socket = new Socket(_display.Endpoint.AddressFamily, SocketType.Stream, ProtocolType.IP);
            socket.Connect(_display.Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "X11 channel-open rejected: couldn't reach local X server at {Endpoint}.", _display.Endpoint);
            // 2 is SSH_OPEN_CONNECT_FAILED (RFC 4254 §5.1). SSH.NET's constant for it is internal.
            SshNetInternals.SendMessage(_session, new ChannelOpenFailureMessage(
                msg.LocalChannelNumber, "Local X server unreachable.", 2u));
            return;
        }

        var ourChannelNumber = SshNetInternals.NextChannelNumber(_session);
        var bridge = new Bridge(socket, msg.LocalChannelNumber, msg.InitialWindowSize);
        lock (_bridgesLock) _bridges[ourChannelNumber] = bridge;

        SshNetInternals.SendMessage(_session, new ChannelOpenConfirmationMessage(
            msg.LocalChannelNumber, LocalWindowSize, LocalPacketSize, ourChannelNumber));

        _ = Task.Run(() => PumpSocketToChannelAsync(ourChannelNumber, bridge));
    }

    /// <summary>Reads from the local X server socket and relays each chunk to the server as channel data, respecting the remote's advertised window.</summary>
    private async Task PumpSocketToChannelAsync(uint ourChannelNumber, Bridge bridge)
    {
        var buffer = new byte[LocalPacketSize];
        try
        {
            while (true)
            {
                var read = await bridge.Socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
                if (read == 0) break;

                await bridge.WaitForRemoteWindowAsync(read).ConfigureAwait(false);
                SshNetInternals.SendMessage(_session, new ChannelDataMessage(bridge.RemoteChannelNumber, buffer[..read]));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "X11 channel {Channel}: local socket read loop ended.", ourChannelNumber);
        }
        finally
        {
            CloseBridge(ourChannelNumber, sendEof: true);
        }
    }

    private void OnChannelDataReceived(object? sender, MessageEventArgs<ChannelDataMessage> e)
    {
        if (!TryGetBridge(e.Message.LocalChannelNumber, out var bridge)) return;
        try
        {
            // Only the very first packet of a connection can be the X11 ConnClientPrefix carrying the
            // auth cookie — every packet after that is ordinary X protocol traffic PolyTerm has no
            // business inspecting or modifying.
            if (!bridge.FirstPacketSeen)
            {
                bridge.FirstPacketSeen = true;
                var firstPacket = new byte[e.Message.Size];
                Array.Copy(e.Message.Data, e.Message.Offset, firstPacket, 0, e.Message.Size);
                var toSend = X11ConnectionSetupRewriter.TryRewriteCookie(firstPacket, _fakeCookie, _realCookie);
                bridge.Socket.Send(toSend, 0, toSend.Length, SocketFlags.None);
            }
            else
            {
                bridge.Socket.Send(e.Message.Data, e.Message.Offset, e.Message.Size, SocketFlags.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "X11 channel {Channel}: local socket write failed.", e.Message.LocalChannelNumber);
            CloseBridge(e.Message.LocalChannelNumber, sendEof: false);
        }
    }

    private void OnChannelWindowAdjustReceived(object? sender, MessageEventArgs<ChannelWindowAdjustMessage> e)
    {
        if (TryGetBridge(e.Message.LocalChannelNumber, out var bridge))
            bridge.AddRemoteWindow(e.Message.BytesToAdd);
    }

    private void OnChannelEofReceived(object? sender, MessageEventArgs<ChannelEofMessage> e) =>
        CloseBridge(e.Message.LocalChannelNumber, sendEof: false);

    private void OnChannelCloseReceived(object? sender, MessageEventArgs<ChannelCloseMessage> e) =>
        CloseBridge(e.Message.LocalChannelNumber, sendEof: false);

    private bool TryGetBridge(uint ourChannelNumber, out Bridge bridge)
    {
        lock (_bridgesLock) return _bridges.TryGetValue(ourChannelNumber, out bridge!);
    }

    private void CloseBridge(uint ourChannelNumber, bool sendEof)
    {
        Bridge? bridge;
        lock (_bridgesLock)
        {
            if (!_bridges.Remove(ourChannelNumber, out bridge)) return;
        }

        if (sendEof)
        {
            try { SshNetInternals.SendMessage(_session, new ChannelEofMessage(bridge.RemoteChannelNumber)); }
            catch { /* session may already be gone */ }
            try { SshNetInternals.SendMessage(_session, new ChannelCloseMessage(bridge.RemoteChannelNumber)); }
            catch { /* session may already be gone */ }
        }
        bridge.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_started)
        {
            _session.ChannelOpenReceived         -= OnChannelOpenReceived;
            _session.ChannelDataReceived         -= OnChannelDataReceived;
            _session.ChannelWindowAdjustReceived -= OnChannelWindowAdjustReceived;
            _session.ChannelEofReceived          -= OnChannelEofReceived;
            _session.ChannelCloseReceived        -= OnChannelCloseReceived;
            try { _session.UnRegisterMessage("SSH_MSG_CHANNEL_OPEN"); } catch { /* session may already be gone */ }
        }
        List<uint> channels;
        lock (_bridgesLock) channels = [.. _bridges.Keys];
        foreach (var ch in channels)
            CloseBridge(ch, sendEof: false);
    }

    /// <summary>
    /// Tracks the remote side's advertised receive window for one X11 channel — how many more bytes
    /// we're allowed to send before we must wait for a <c>ChannelWindowAdjustMessage</c>.
    /// <see cref="SemaphoreSlim"/> only supports waiting for exactly one permit per call, not "wait
    /// until N are available" (needed here since we send variable-sized chunks), so this tracks the
    /// remaining window as a plain counter and uses the semaphore only as a "something changed, go
    /// re-check the counter" signal.
    /// </summary>
    private sealed class Bridge(Socket socket, uint remoteChannelNumber, uint initialRemoteWindow) : IDisposable
    {
        private readonly object _windowLock = new();
        private readonly SemaphoreSlim _windowChanged = new(0);
        private long _remoteWindowRemaining = initialRemoteWindow;

        public Socket Socket { get; } = socket;
        public uint RemoteChannelNumber { get; } = remoteChannelNumber;

        /// <summary>Set true after this bridge's first data packet has been seen — only that one can be the ConnClientPrefix carrying the auth cookie (see <see cref="OnChannelDataReceived"/>).</summary>
        public bool FirstPacketSeen { get; set; }

        public void AddRemoteWindow(uint bytesToAdd)
        {
            lock (_windowLock) _remoteWindowRemaining += bytesToAdd;
            _windowChanged.Release();
        }

        public async Task WaitForRemoteWindowAsync(int needed)
        {
            while (true)
            {
                lock (_windowLock)
                {
                    if (_remoteWindowRemaining >= needed)
                    {
                        _remoteWindowRemaining -= needed;
                        return;
                    }
                }
                await _windowChanged.WaitAsync().ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            Socket.Dispose();
            _windowChanged.Dispose();
        }
    }
}
