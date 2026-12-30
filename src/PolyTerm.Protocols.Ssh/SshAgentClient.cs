using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;

namespace PolyTerm.Protocols.Ssh;

/// <summary>A key an SSH agent holds: its type, and the public key (or certificate) as sent to a server.</summary>
internal sealed record SshAgentKey(string Type, byte[] Blob);

/// <summary>The agent couldn't be reached, sent something that isn't an agent's answer, or refused the request.</summary>
internal sealed class SshAgentException(string message) : IOException(message);

/// <summary>
/// The two agent requests PolyTerm needs: list the keys, and sign with one (issue #194). SSH.NET has no agent
/// support. The private keys never leave the agent. Each request uses its own connection, so nothing stays open.
/// The protocol is draft-ietf-sshm-ssh-agent.
/// </summary>
/// <param name="endpoint">A Unix socket's path, or on Windows a pipe's name without <c>\\.\pipe\</c>.</param>
internal sealed class SshAgentClient(string endpoint)
{
    private const string WindowsPipePrefix = @"\\.\pipe\";
    private const string WindowsOpenSshPipe = "openssh-ssh-agent";

    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;

    /// <summary>OpenSSH's own limit on an agent message.</summary>
    private const int MaxMessageLength = 256 * 1024;

    /// <summary>Listing keys doesn't normally ask the user anything.</summary>
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Signing can wait for a person to confirm or to touch a security key. OpenSSH servers wait two minutes for a login.</summary>
    private static readonly TimeSpan SignTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The agent <c>ssh</c> would use: <c>SSH_AUTH_SOCK</c>, or on Windows the OpenSSH agent's pipe. Null if there's none.
    /// On Windows <c>SSH_AUTH_SOCK</c> counts only if it names a pipe: Git Bash sets it to a path nothing else can use.
    /// </summary>
    public static SshAgentClient? ForCurrentUser() =>
        EndpointFor(Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"), OperatingSystem.IsWindows()) is { } endpoint
            ? new SshAgentClient(endpoint)
            : null;

    internal static string? EndpointFor(string? authSock, bool isWindows)
    {
        if (!isWindows) return string.IsNullOrEmpty(authSock) ? null : authSock;

        var name = authSock?.Replace('/', '\\');
        return name is not null && name.Length > WindowsPipePrefix.Length
               && name.StartsWith(WindowsPipePrefix, StringComparison.OrdinalIgnoreCase)
            ? name[WindowsPipePrefix.Length..]
            : WindowsOpenSshPipe;
    }

    /// <summary>The keys the agent offers, in its order.</summary>
    public async Task<IReadOnlyList<SshAgentKey>> ListKeysAsync(CancellationToken ct)
    {
        var answer = new WireReader(await SendAsync([RequestIdentities], IdentitiesAnswer, ListTimeout, ct).ConfigureAwait(false));
        var count = answer.ReadUInt32();
        var keys = new List<SshAgentKey>();
        for (var i = 0u; i < count; i++)
        {
            var blob = answer.ReadString();
            answer.ReadString(); // the comment
            keys.Add(new SshAgentKey(Encoding.ASCII.GetString(new WireReader(blob).ReadString()), blob));
        }
        return keys;
    }

    /// <summary>Has the agent sign <paramref name="data"/>. Returns the signature in the form a server expects.</summary>
    public async Task<byte[]> SignAsync(byte[] keyBlob, byte[] data, uint flags, CancellationToken ct)
    {
        var request = new MemoryStream();
        request.WriteByte(SignRequest);
        WriteString(request, keyBlob);
        WriteString(request, data);
        WriteUInt32(request, flags);
        return new WireReader(await SendAsync(request.ToArray(), SignResponse, SignTimeout, ct).ConfigureAwait(false)).ReadString();
    }

    internal static void WriteString(Stream stream, byte[] value)
    {
        WriteUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    /// <summary>Sends one request and returns what follows the type byte of the answer.</summary>
    private async Task<byte[]> SendAsync(byte[] request, byte expectedAnswer, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await using var stream = await ConnectAsync(limit.Token).ConfigureAwait(false);

            var framed = new MemoryStream();
            WriteString(framed, request);
            await stream.WriteAsync(framed.ToArray(), limit.Token).ConfigureAwait(false);
            await stream.FlushAsync(limit.Token).ConfigureAwait(false);

            var header = new byte[4];
            await stream.ReadExactlyAsync(header, limit.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length is 0 or > MaxMessageLength)
                throw new SshAgentException("The SSH agent sent an answer of an impossible length.");

            var answer = new byte[length];
            await stream.ReadExactlyAsync(answer, limit.Token).ConfigureAwait(false);
            return answer[0] == expectedAnswer
                ? answer[1..]
                : throw new SshAgentException("The SSH agent refused the request.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SshAgentException("The SSH agent took too long to answer.");
        }
    }

    private async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            // Identification: whoever owns the pipe may learn who we are, but not act as us.
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                // Connecting waits for the pipe to appear. With no agent running it never does, so don't wait long.
                await pipe.ConnectAsync(250, ct).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Reads SSH's length-prefixed values, refusing lengths that run past the end.</summary>
    internal sealed class WireReader(byte[] data)
    {
        private int _position;

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));

        public byte[] ReadString() => Take(ReadUInt32()).ToArray();

        private ReadOnlySpan<byte> Take(uint length)
        {
            if (length > data.Length - _position)
                throw new SshAgentException("The SSH agent sent an answer that ends too soon.");
            var taken = data.AsSpan(_position, (int)length);
            _position += (int)length;
            return taken;
        }
    }
}
