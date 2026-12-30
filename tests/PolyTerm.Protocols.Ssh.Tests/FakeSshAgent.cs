using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using Renci.SshNet;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// An SSH agent holding the keys it's given, on a pipe of its own: a named pipe on Windows and a Unix socket
/// elsewhere, which is what .NET makes of a pipe whose name is a path.
/// </summary>
internal sealed class FakeSshAgent : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly PrivateKeyFile[] _keys;
    private readonly Task _serving;
    private int _signatures;

    public FakeSshAgent(params PrivateKeyFile[] keys)
    {
        _keys = keys;
        var name = $"pt-{Guid.NewGuid():N}"[..15];
        // Straight under /tmp: macOS allows about 104 characters for a socket's path, and its own temp folder is long.
        Endpoint = OperatingSystem.IsWindows() ? name : $"/tmp/{name}";
        _serving = ServeAsync(NewPipe());
    }

    public string Endpoint { get; }
    public SshAgentClient Client => new(Endpoint);

    /// <summary>Refuse to sign, as when the user says no.</summary>
    public bool RefuseToSign { get; init; }

    /// <summary>Never answer a request to sign, as when the user hasn't decided.</summary>
    public bool NeverSign { get; init; }

    /// <summary>What to answer every request with, instead of a proper answer.</summary>
    public byte[]? RawAnswer { get; init; }

    public int Signatures => Volatile.Read(ref _signatures);
    public uint LastFlags { get; private set; }

    private NamedPipeServerStream NewPipe() =>
        new(Endpoint, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
                var connected = pipe;
                pipe = NewPipe(); // ready for the next client before this one is answered
                await using (connected)
                {
                    try { await AnswerAsync(connected); }
                    catch (IOException) { } // the client went away
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { await pipe.DisposeAsync(); }
    }

    private async Task AnswerAsync(Stream stream)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, _stop.Token);
        var request = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
        await stream.ReadExactlyAsync(request, _stop.Token);

        if (request[0] == 13 && NeverSign)
        {
            await stream.CopyToAsync(Stream.Null, _stop.Token); // until the client hangs up
            return;
        }

        var answer = new MemoryStream();
        SshAgentClient.WriteString(answer, request[0] == 11 ? ListKeys() : Sign(request));
        await stream.WriteAsync(RawAnswer ?? answer.ToArray(), _stop.Token);
        await stream.FlushAsync(_stop.Token);
    }

    private byte[] ListKeys()
    {
        var answer = new MemoryStream();
        answer.Write([12, 0, 0, 0, (byte)_keys.Length]);
        foreach (var key in _keys)
        {
            SshAgentClient.WriteString(answer, key.HostKeyAlgorithms.First().Data);
            SshAgentClient.WriteString(answer, "a comment"u8.ToArray());
        }
        return answer.ToArray();
    }

    private byte[] Sign(byte[] request)
    {
        if (RefuseToSign) return [5]; // SSH_AGENT_FAILURE
        Interlocked.Increment(ref _signatures);

        var position = 1;
        byte[] Next()
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(position));
            var value = request[(position + 4)..(position + 4 + length)];
            position += 4 + length;
            return value;
        }
        var blob = Next();
        var data = Next();
        LastFlags = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(position));

        var key = _keys.Single(k => k.HostKeyAlgorithms.First().Data.AsSpan().SequenceEqual(blob));
        var name = LastFlags switch { 4 => "rsa-sha2-512", 2 => "rsa-sha2-256", _ => null };
        var algorithm = key.HostKeyAlgorithms.First(a => name is null || a.Name == name);

        var answer = new MemoryStream();
        answer.WriteByte(14);
        SshAgentClient.WriteString(answer, algorithm.Sign(data));
        return answer.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _serving;
        _stop.Dispose();
        if (!OperatingSystem.IsWindows()) File.Delete(Endpoint);
    }
}
