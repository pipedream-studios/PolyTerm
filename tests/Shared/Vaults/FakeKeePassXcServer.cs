using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.TestSupport;

/// <summary>
/// A stand-in for KeePassXC with browser integration on: a real named pipe (Windows) or Unix socket, speaking the
/// <c>keepassxc-browser</c> protocol. Written from KeePassXC 2.8.0's <c>src/browser</c> (<c>BrowserHost</c>,
/// <c>BrowserAction</c>, <c>BrowserService</c>) and what issue #501 saw on real installs, not from PolyTerm's client.
/// Keep it behaving like that. It shares only <see cref="NaClBox"/>, which has its own test against NaCl's vectors.
/// </summary>
internal sealed partial class FakeKeePassXcServer : IDisposable
{
    public sealed record Entry(string Uuid, string Title, string Url, string Username, string Password)
    {
        public bool Recycled { get; init; }
    }

    /// <summary>A database KeePassXC can have in front. Its browser keys are kept inside it.</summary>
    public sealed class Database(string hash)
    {
        public string Hash { get; } = hash;
        public ConcurrentDictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
        public List<Entry> Entries { get; } = [];
    }

    /// <summary>What the user does with the access dialog.</summary>
    public sealed record Access(bool Allow, bool Remember = false);

    private sealed class Client
    {
        public byte[] PublicKey = [];
        public byte[] SecretKey = [];
        public bool Associated;
    }

    private sealed record Connection(Stream Stream, SemaphoreSlim Writing);

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, Client> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Connection, bool> _connections = new();
    private readonly ConcurrentDictionary<(string Uuid, string Host), bool> _remembered = new();
    private readonly string? _directory;
    private readonly Lock _pipeGate = new();
    private NamedPipeServerStream? _waitingPipe;
    private Socket? _listener;
    private int _prompting;
    private int _associations;

    public KeePassXcEndpoint Endpoint { get; }

    public Database Current { get; set; } = new(NewHash());

    public bool Locked { get; private set; }

    /// <summary>The "Allow limited access to all entries" setting.</summary>
    public bool AllowListing { get; set; }

    /// <summary>The name the user types in the association dialog; null cancels it.</summary>
    public Func<Task<string?>> AnswerAssociation { get; set; }

    /// <summary>Answers the access dialog shown for entries that haven't been allowed or refused for good.</summary>
    public Func<Task<Access>> AnswerAccess { get; set; } = () => Task.FromResult(new Access(Allow: true));

    /// <summary>Take connections and close them at once, as a KeePassXC that is quitting can.</summary>
    public bool DropConnections { get; set; }

    public int UnlockRequests { get; private set; }

    /// <summary>The <c>url</c> of each lookup, in order.</summary>
    public ConcurrentQueue<string> Lookups { get; } = new();

    public FakeKeePassXcServer()
    {
        AnswerAssociation = () => Task.FromResult<string?>($"PolyTerm {Interlocked.Increment(ref _associations)}");

        if (OperatingSystem.IsWindows())
        {
            Endpoint = new($"polyterm-test-{Guid.NewGuid():N}", []);
            _waitingPipe = NewPipe();
            _ = Task.Run(AcceptPipesAsync);
        }
        else
        {
            // A Unix socket path has to be short.
            _directory = Directory.CreateTempSubdirectory("kx-").FullName;
            Endpoint = new(null, [Path.Combine(_directory, "s")]);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(Endpoint.SocketPaths[0]));
            _listener.Listen();
            _ = Task.Run(AcceptSocketsAsync);
        }
    }

    public Entry Add(string title, string url, string username = "root", string password = "secret")
    {
        var entry = new Entry(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), title, url, username, password);
        Current.Entries.Add(entry);
        return entry;
    }

    /// <summary>The user removes PolyTerm's key in the database's settings, so it has to pair again.</summary>
    public void ForgetClients() => Current.Keys.Clear();

    public async Task LockAsync()
    {
        Locked = true;
        await BroadcastAsync("database-locked").ConfigureAwait(false);
    }

    public async Task UnlockAsync()
    {
        Locked = false;
        await BroadcastAsync("database-unlocked").ConfigureAwait(false);
    }

    /// <summary>Closes every connection, and goes on listening.</summary>
    public void Disconnect()
    {
        foreach (var connection in _connections.Keys) connection.Stream.Dispose();
    }

    /// <summary>KeePassXC quits: locking the database first if it was unlocked, as seen on real installs.</summary>
    public async Task QuitAsync()
    {
        if (!Locked) await LockAsync().ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _listener?.Dispose();
        _listener = null;
        // Now, not when the accept loop notices: until then a client can still connect.
        lock (_pipeGate) _waitingPipe?.Dispose();
        foreach (var connection in _connections.Keys) connection.Stream.Dispose();
        if (_directory is not null) Directory.Delete(_directory, recursive: true);
    }

    private static string NewHash() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private NamedPipeServerStream NewPipe() => new(Endpoint.PipeName!, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptPipesAsync()
    {
        try
        {
            while (true)
            {
                var pipe = _waitingPipe!;
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                lock (_pipeGate)
                {
                    if (_cts.IsCancellationRequested) return;
                    _waitingPipe = NewPipe();
                }

                _ = Task.Run(() => ServeAsync(pipe));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private async Task AcceptSocketsAsync()
    {
        var listener = _listener!;
        try
        {
            while (true)
            {
                var socket = await listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => ServeAsync(new NetworkStream(socket, ownsSocket: true)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(Stream stream)
    {
        if (DropConnections)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            return;
        }

        var connection = new Connection(stream, new SemaphoreSlim(1, 1));
        _connections[connection] = true;
        var pending = new List<byte>();
        var buffer = new byte[4096];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false)) > 0)
            {
                pending.AddRange(buffer.AsSpan(0, read));

                // BrowserHost splits what it reads at each '}': a nested object would be torn apart.
                int end;
                while ((end = pending.IndexOf((byte)'}')) >= 0)
                {
                    var text = pending.GetRange(0, end + 1).ToArray();
                    pending.RemoveRange(0, end + 1);
                    if (JsonNode.Parse(text) is not JsonObject message) continue;
                    if (await HandleAsync(message).ConfigureAwait(false) is { } reply)
                        await SendAsync(connection, reply).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
            or JsonException)
        {
        }
        finally
        {
            _connections.TryRemove(connection, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task SendAsync(Connection connection, JsonObject message)
    {
        await connection.Writing.WaitAsync().ConfigureAwait(false);
        try
        {
            // One compact object after another, with nothing between them.
            await connection.Stream.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString())).ConfigureAwait(false);
            await connection.Stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            connection.Writing.Release();
        }
    }

    private async Task BroadcastAsync(string action)
    {
        foreach (var connection in _connections.Keys)
            await SendAsync(connection, new JsonObject { ["action"] = action }).ConfigureAwait(false);
    }

    private static JsonObject Error(string action, int code, string text) => new()
    {
        ["action"] = action,
        ["errorCode"] = code.ToString(CultureInfo.InvariantCulture),
        ["error"] = text,
    };

    private static string Text(JsonObject json, string name) => (string?)json[name] ?? "";

    private static byte[] Next(byte[] nonce)
    {
        var next = (byte[])nonce.Clone();
        for (var i = 0; i < next.Length && ++next[i] == 0; i++)
        {
        }

        return next;
    }

    private async Task<JsonObject?> HandleAsync(JsonObject outer)
    {
        var action = Text(outer, "action");
        var clientId = Text(outer, "clientID");
        if (clientId.Length == 0) return null;
        var client = _clients.GetOrAdd(clientId, _ => new Client());

        if (action != "change-public-keys" && Locked)
        {
            if (client.PublicKey.Length == 0) return Error(action, 3, "Client public key not received");
            if (Text(outer, "triggerUnlock") == "true") UnlockRequests++;
            return Error(action, 1, "Database not opened");
        }

        var nonce = Convert.FromBase64String(Text(outer, "nonce"));
        if (action == "change-public-keys")
        {
            client.Associated = false;
            client.PublicKey = Convert.FromBase64String(Text(outer, "publicKey"));
            client.SecretKey = NaClBox.NewSecretKey();
            return new JsonObject
            {
                ["version"] = "2.8.0",
                ["success"] = "true",
                ["nonce"] = Convert.ToBase64String(Next(nonce)),
                ["action"] = action,
                ["publicKey"] = Convert.ToBase64String(NaClBox.PublicKey(client.SecretKey)),
            };
        }

        if (client.PublicKey.Length == 0) return Error(action, 4, "Cannot decrypt message");
        var key = NaClBox.SharedKey(client.PublicKey, client.SecretKey);
        JsonObject request;
        try
        {
            request = JsonNode.Parse(NaClBox.Open(key, nonce, Convert.FromBase64String(Text(outer, "message"))))!.AsObject();
        }
        catch (CryptographicException)
        {
            return Error(action, 4, "Cannot decrypt message");
        }

        var database = Current;
        var replyNonce = Next(nonce);
        JsonObject Success(params (string Name, JsonNode? Value)[] fields)
        {
            var inner = new JsonObject
            {
                ["version"] = "2.8.0",
                ["success"] = "true",
                ["nonce"] = Convert.ToBase64String(replyNonce),
            };
            foreach (var (name, value) in fields) inner[name] = value;
            return new JsonObject
            {
                ["action"] = action,
                ["message"] = Convert.ToBase64String(NaClBox.Seal(key, replyNonce, Encoding.UTF8.GetBytes(inner.ToJsonString()))),
                ["nonce"] = Convert.ToBase64String(replyNonce),
            };
        }

        switch (action)
        {
            case "get-databasehash":
                return Success(("hash", database.Hash));

            case "associate":
                {
                    if (Text(request, "key") != Convert.ToBase64String(client.PublicKey))
                        return Error(action, 8, "KeePassXC association failed, try again");
                    var name = await AnswerAssociation().WaitAsync(_cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(name)) return Error(action, 6, "Action cancelled or denied");
                    database.Keys[name] = Text(request, "idKey");
                    client.Associated = true;
                    return Success(("hash", database.Hash), ("id", name));
                }

            case "test-associate":
                {
                    var id = Text(request, "id");
                    var idKey = Text(request, "key");
                    if (id.Length == 0 || idKey.Length == 0) return Error(action, 1, "Database not opened");
                    if (!database.Keys.TryGetValue(id, out var saved) || saved != idKey)
                        return Error(action, 8, "KeePassXC association failed, try again");
                    client.Associated = true;
                    return Success(("hash", database.Hash), ("id", id));
                }

            case "get-logins":
                {
                    if (!client.Associated) return Error(action, 8, "KeePassXC association failed, try again");
                    var url = Text(request, "url");
                    if (url.Length == 0) return Error(action, 14, "No URL provided");
                    Lookups.Enqueue(url);
                    var known = request["keys"] is JsonArray keys && keys.Any(k =>
                        database.Keys.TryGetValue(Text(k!.AsObject(), "id"), out var saved) && saved == Text(k!.AsObject(), "key"));
                    var found = known
                        ? database.Entries.Where(e => !e.Recycled && Matches(e.Url, url)).ToList()
                        : [];
                    var (matched, entries) = await ConfirmAsync(found, HostOf(url)).ConfigureAwait(false);
                    if (!matched) return Error(action, 15, "No logins found");
                    return Success(("count", entries.Count), ("hash", database.Hash), ("id", Text(request, "id")),
                        ("entries", new JsonArray(entries.Select(e => (JsonNode)new JsonObject
                        {
                            ["login"] = e.Username,
                            ["password"] = e.Password,
                            ["name"] = e.Title,
                            ["uuid"] = e.Uuid,
                            ["group"] = "Root",
                            ["stringFields"] = new JsonArray(),
                        }).ToArray())));
                }

            case "get-database-entries":
                {
                    if (!client.Associated) return Error(action, 8, "KeePassXC association failed, try again");
                    if (!AllowListing) return Error(action, 19, "Access to all entries is denied");
                    var listed = database.Entries.Where(e => !e.Recycled).ToList();
                    if (listed.Count == 0) return Error(action, 16, "No groups found");
                    return Success(("entries", new JsonArray(listed.Select(e => (JsonNode)new JsonObject
                    {
                        ["title"] = e.Title,
                        ["uuid"] = e.Uuid,
                        ["url"] = e.Url,
                    }).ToArray())));
                }

            default:
                return Error(action, 12, "Incorrect action");
        }
    }

    /// <summary>
    /// <c>findEntries</c> and <c>confirmEntries</c>. Matched is false when nothing matched or everything that did was
    /// refused for good; a refusal in the dialog, or a dialog already open, gives a match with no entries.
    /// </summary>
    private async Task<(bool Matched, List<Entry> Entries)> ConfirmAsync(List<Entry> found, string host)
    {
        var allowed = new List<Entry>();
        var ask = new List<Entry>();
        foreach (var entry in found)
        {
            if (!_remembered.TryGetValue((entry.Uuid, host), out var allow)) ask.Add(entry);
            else if (allow) allowed.Add(entry);
        }

        if (allowed.Count == 0 && ask.Count == 0) return (false, allowed);
        if (ask.Count == 0 || Interlocked.CompareExchange(ref _prompting, 1, 0) != 0) return (true, allowed);
        try
        {
            var answer = await AnswerAccess().WaitAsync(_cts.Token).ConfigureAwait(false);
            if (answer.Allow) allowed.AddRange(ask);
            if (answer.Remember)
            {
                foreach (var entry in ask) _remembered[(entry.Uuid, host)] = answer.Allow;
            }

            return (true, allowed);
        }
        finally
        {
            Volatile.Write(ref _prompting, 0);
        }
    }

    [GeneratedRegex(@"^(?<scheme>[a-z][a-z0-9+.\-]*)://(?:[^@/]*@)?(?<host>\[[^\]]*\]|[^:/]*)(?::(?<port>\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex AddressPattern();

    private static string HostOf(string url) => AddressPattern().Match(url).Groups["host"].Value.ToLowerInvariant();

    /// <summary>
    /// <c>handleURL</c> with "Match URL scheme" on, as #501 saw it: an entry with no scheme counts as https, a port in
    /// the entry has to be asked for, and the host is matched as a plain suffix within the same base domain.
    /// </summary>
    private static bool Matches(string entryUrl, string address)
    {
        if (entryUrl.Length == 0) return false;
        var entry = AddressPattern().Match(entryUrl.Contains("://", StringComparison.Ordinal) ? entryUrl : $"https://{entryUrl}");
        var site = AddressPattern().Match(address);
        if (!entry.Success || !site.Success) return false;

        var entryHost = entry.Groups["host"].Value.ToLowerInvariant();
        var siteHost = site.Groups["host"].Value.ToLowerInvariant();
        if (entryHost.Length == 0 || entryHost.Contains('*')) return false;
        if (entry.Groups["port"].Success && entry.Groups["port"].Value != site.Groups["port"].Value) return false;
        if (!entry.Groups["scheme"].Value.Equals(site.Groups["scheme"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        return BaseDomain(siteHost) == BaseDomain(entryHost) && siteHost.EndsWith(entryHost, StringComparison.Ordinal);
    }

    private static string BaseDomain(string host) => string.Join('.', host.Split('.').TakeLast(2));
}
