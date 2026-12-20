using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Engine.Credentials;

/// <summary>KeePassXC's error numbers (<c>BrowserMessageBuilder.h</c>), for the ones PolyTerm acts on.</summary>
public static class KeePassXcError
{
    /// <summary>Not one of KeePassXC's: it didn't answer, or answered something PolyTerm can't read.</summary>
    public const int None = 0;
    public const int DatabaseNotOpened = 1;
    public const int ActionCancelledOrDenied = 6;
    public const int AssociationFailed = 8;
    public const int NoLoginsFound = 15;
    public const int NoGroupsFound = 16;
    public const int AccessToAllEntriesDenied = 19;
}

/// <summary>A request to KeePassXC failed.</summary>
public class KeePassXcException(string message, int errorCode = KeePassXcError.None, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>One of <see cref="KeePassXcError"/>, or another of KeePassXC's numbers.</summary>
    public int ErrorCode { get; } = errorCode;
}

/// <summary>Nothing answered: KeePassXC isn't running, or browser integration is off.</summary>
public sealed class KeePassXcNotRunningException(Exception? inner = null)
    : KeePassXcException("KeePassXC isn't answering: start it, and turn on browser integration.", inner: inner);

/// <summary>The connection closed while PolyTerm was using it.</summary>
internal sealed class KeePassXcConnectionLostException(Exception? inner = null)
    : KeePassXcException("The connection to KeePassXC was lost.", inner: inner);

/// <summary>A pairing with one database: what KeePassXC calls the connection, and the key that proves it's PolyTerm.</summary>
/// <param name="Id">The name the user gave the connection in KeePassXC.</param>
/// <param name="IdKey">The key saved in the database with it, in Base64.</param>
public sealed record KeePassXcAssociation(string Id, string IdKey)
{
    public override string ToString() => $"KeePassXcAssociation {{ Id = {Id} }}";
}

/// <summary>An entry found for an address. KeePassXC doesn't say which URL the entry has.</summary>
public sealed record KeePassXcLogin(string Uuid, string Name, string Username, string Password, string Group)
{
    public override string ToString() => $"KeePassXcLogin {{ Uuid = {Uuid}, Name = {Name} }}";
}

/// <summary>An entry in the full list, which has no username.</summary>
public sealed record KeePassXcEntry(string Uuid, string Title, string Url);

/// <summary>
/// One connection to a running KeePassXC, speaking its browser-integration protocol (<c>keepassxc-browser</c>):
/// an exchange of session keys, then requests encrypted with NaCl <c>crypto_box</c>. Written from KeePassXC 2.8.0's
/// <c>src/browser</c> and checked against it (issues #501, #654).
/// <para>
/// Requests go one at a time. A request that times out or is cancelled closes the connection, since its reply could
/// still arrive; make a new client to carry on.
/// </para>
/// </summary>
public sealed class KeePassXcClient : IAsyncDisposable
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    // While KeePassXC asks the user to allow access, it answers any other lookup with no entries (issue #501), so
    // lookups are sent one at a time across every connection to the same KeePassXC.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_lookupGates = new(StringComparer.Ordinal);

    private readonly Stream _stream;
    private readonly ILogger<KeePassXcClient> _logger;
    private readonly SemaphoreSlim _lookupGate;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly string _clientId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(NaClBox.NonceSize));
    private readonly byte[] _secretKey = NaClBox.NewSecretKey();
    private Task _reading = Task.CompletedTask;
    private TaskCompletionSource<JsonElement>? _pending;
    private byte[] _sharedKey = [];
    private int _closed;

    /// <summary>How long to wait for a reply that needs nothing from the user.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait while the user answers a KeePassXC dialog.</summary>
    public TimeSpan UserTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// False once the connection has closed. <see cref="Disconnected"/> isn't raised again for one that closed
    /// before it was subscribed to.
    /// </summary>
    public bool IsConnected => Volatile.Read(ref _closed) == 0;

    /// <summary>A database was locked (true) or unlocked (false). Raised on a background thread.</summary>
    public event Action<bool>? LockChanged;

    /// <summary>KeePassXC closed the connection, as it does when it quits. Raised on a background thread.</summary>
    public event Action? Disconnected;

    private KeePassXcClient(Stream stream, ILogger<KeePassXcClient> logger, SemaphoreSlim lookupGate)
    {
        _stream = stream;
        _logger = logger;
        _lookupGate = lookupGate;
    }

    /// <summary>Connects and exchanges session keys. Works whether or not a database is unlocked.</summary>
    /// <exception cref="KeePassXcNotRunningException">Nothing answered.</exception>
    public static async Task<KeePassXcClient> ConnectAsync(
        KeePassXcEndpoint endpoint, ILogger<KeePassXcClient> logger, CancellationToken ct = default)
    {
        var stream = await endpoint.OpenAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        var gate = s_lookupGates.GetOrAdd(
            endpoint.PipeName ?? string.Join('|', endpoint.SocketPaths), _ => new SemaphoreSlim(1, 1));
        var client = new KeePassXcClient(stream, logger, gate);
        try
        {
            client._reading = Task.Run(client.ReadAsync, CancellationToken.None);
            await client.ExchangeKeysAsync(ct).ConfigureAwait(false);
            return client;
        }
        catch (KeePassXcConnectionLostException ex)
        {
            // A KeePassXC that is quitting can still take a connection, and then drop it.
            await client.DisposeAsync().ConfigureAwait(false);
            throw new KeePassXcNotRunningException(ex);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Identifies the database KeePassXC has in front, which is the one the other requests work on.</summary>
    /// <param name="triggerUnlock">
    /// Have KeePassXC show its unlock window if it's locked. It still answers straight away that it's locked;
    /// <see cref="LockChanged"/> says when it has been unlocked.
    /// </param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="KeePassXcException"><see cref="KeePassXcError.DatabaseNotOpened"/> while it's locked.</exception>
    public async Task<string> GetDatabaseHashAsync(bool triggerUnlock = false, CancellationToken ct = default)
    {
        var reply = await RequestAsync("get-databasehash", null, RequestTimeout, triggerUnlock, ct).ConfigureAwait(false);
        return Text(reply, "hash");
    }

    /// <summary>
    /// Pairs with the database in front. KeePassXC asks the user to name the connection, and answers when they do.
    /// </summary>
    /// <exception cref="KeePassXcException"><see cref="KeePassXcError.ActionCancelledOrDenied"/> if the user cancels.</exception>
    public async Task<KeePassXcAssociation> AssociateAsync(CancellationToken ct = default)
    {
        var idKey = Convert.ToBase64String(NaClBox.PublicKey(NaClBox.NewSecretKey()));
        var sessionKey = Convert.ToBase64String(NaClBox.PublicKey(_secretKey));
        var reply = await RequestAsync("associate",
            json =>
            {
                json.WriteString("key", sessionKey);
                json.WriteString("idKey", idKey);
            },
            UserTimeout, triggerUnlock: false, ct).ConfigureAwait(false);
        return new(Text(reply, "id"), idKey);
    }

    /// <summary>
    /// Whether the database in front still accepts <paramref name="association"/>. Needed on each connection before
    /// entries can be read.
    /// </summary>
    public async Task<bool> TestAssociateAsync(KeePassXcAssociation association, CancellationToken ct = default)
    {
        try
        {
            await RequestAsync("test-associate",
                json =>
                {
                    json.WriteString("id", association.Id);
                    json.WriteString("key", association.IdKey);
                },
                RequestTimeout, triggerUnlock: false, ct).ConfigureAwait(false);
            return true;
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.AssociationFailed)
        {
            return false;
        }
    }

    /// <summary>
    /// The entries for <paramref name="url"/>. KeePassXC may first ask the user to allow it; an empty result also
    /// means they refused.
    /// </summary>
    public async Task<IReadOnlyList<KeePassXcLogin>> GetLoginsAsync(
        string url, KeePassXcAssociation association, CancellationToken ct = default)
    {
        await _lookupGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var reply = await RequestAsync("get-logins",
                json =>
                {
                    json.WriteString("url", url);
                    json.WriteString("id", association.Id);
                    json.WriteStartArray("keys");
                    json.WriteStartObject();
                    json.WriteString("id", association.Id);
                    json.WriteString("key", association.IdKey);
                    json.WriteEndObject();
                    json.WriteEndArray();
                },
                UserTimeout, triggerUnlock: false, ct).ConfigureAwait(false);

            return Items(reply, "entries")
                .Select(e => new KeePassXcLogin(
                    Text(e, "uuid"), Text(e, "name"), Text(e, "login"), Text(e, "password"), Text(e, "group")))
                .ToList();
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.NoLoginsFound)
        {
            return [];
        }
        finally
        {
            _lookupGate.Release();
        }
    }

    /// <summary>
    /// Every entry outside the recycle bin, or null when the user hasn't allowed that ("Allow limited access to all
    /// entries").
    /// </summary>
    public async Task<IReadOnlyList<KeePassXcEntry>?> GetDatabaseEntriesAsync(CancellationToken ct = default)
    {
        try
        {
            var reply = await RequestAsync("get-database-entries", null, RequestTimeout, triggerUnlock: false, ct)
                .ConfigureAwait(false);
            return Items(reply, "entries")
                .Select(e => new KeePassXcEntry(Text(e, "uuid"), Text(e, "title"), Text(e, "url")))
                .ToList();
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.AccessToAllEntriesDenied)
        {
            return null;
        }
        catch (KeePassXcException ex) when (ex.ErrorCode == KeePassXcError.NoGroupsFound)
        {
            return [];
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _reading.ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(_secretKey);
        CryptographicOperations.ZeroMemory(_sharedKey);
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _closing.Cancel();
        _stream.Dispose();
        _pending?.TrySetException(new KeePassXcConnectionLostException());
    }

    private async Task ExchangeKeysAsync(CancellationToken ct)
    {
        var nonce = RandomNumberGenerator.GetBytes(NaClBox.NonceSize);
        var reply = await SendAsync("change-public-keys", Json(json =>
        {
            json.WriteString("action", "change-public-keys");
            json.WriteString("publicKey", Convert.ToBase64String(NaClBox.PublicKey(_secretKey)));
            json.WriteString("nonce", Convert.ToBase64String(nonce));
            json.WriteString("clientID", _clientId);
        }), RequestTimeout, ct).ConfigureAwait(false);

        CheckNonce(nonce, reply);
        try
        {
            _sharedKey = NaClBox.SharedKey(Convert.FromBase64String(Text(reply, "publicKey")), _secretKey);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            throw new KeePassXcException("KeePassXC sent a public key PolyTerm can't use.", inner: ex);
        }
    }

    /// <summary>Sends an encrypted request and returns the decrypted reply.</summary>
    private async Task<JsonElement> RequestAsync(
        string action, Action<Utf8JsonWriter>? fields, TimeSpan timeout, bool triggerUnlock, CancellationToken ct)
    {
        var nonce = RandomNumberGenerator.GetBytes(NaClBox.NonceSize);
        var plain = Json(json =>
        {
            json.WriteString("action", action);
            fields?.Invoke(json);
        });
        var box = NaClBox.Seal(_sharedKey, nonce, plain);

        // KeePassXC splits what it reads at each '}', so this outer object must stay flat.
        var reply = await SendAsync(action, Json(json =>
        {
            json.WriteString("action", action);
            json.WriteString("message", Convert.ToBase64String(box));
            json.WriteString("nonce", Convert.ToBase64String(nonce));
            json.WriteString("clientID", _clientId);
            if (triggerUnlock) json.WriteString("triggerUnlock", "true");
        }), timeout, ct).ConfigureAwait(false);

        var replyNonce = CheckNonce(nonce, reply);
        byte[] opened = [];
        try
        {
            opened = NaClBox.Open(_sharedKey, replyNonce, Convert.FromBase64String(Text(reply, "message")));
            using var document = JsonDocument.Parse(opened);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
        {
            throw new KeePassXcException("PolyTerm couldn't read KeePassXC's reply.", inner: ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(opened);
        }
    }

    /// <summary>Writes one message and waits for its reply, which is never encrypted when it's an error.</summary>
    private async Task<JsonElement> SendAsync(string action, byte[] message, TimeSpan timeout, CancellationToken ct)
    {
        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = pending;
            if (Volatile.Read(ref _closed) != 0) throw new KeePassXcConnectionLostException();

            JsonElement reply;
            try
            {
                await _stream.WriteAsync(message, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
                reply = await pending.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                Close();
                throw new KeePassXcException("KeePassXC didn't answer in time.", inner: ex);
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Close();
                throw new KeePassXcConnectionLostException(ex);
            }

            if (reply.TryGetProperty("errorCode", out _))
            {
                var code = int.TryParse(Text(reply, "errorCode"), out var number) ? number : KeePassXcError.None;
                _logger.LogDebug("KeePassXC answered {Action} with error {Code}.", action, code);
                throw new KeePassXcException($"KeePassXC: {Text(reply, "error")}", code);
            }

            return reply;
        }
        finally
        {
            _pending = null;
            _requestGate.Release();
        }
    }

    /// <summary>Reads what KeePassXC writes: JSON objects with nothing between them.</summary>
    private async Task ReadAsync()
    {
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            while (true)
            {
                var read = await _stream.ReadAsync(buffer.GetMemory(4096), _closing.Token).ConfigureAwait(false);
                if (read == 0) break;
                buffer.Advance(read);

                while (TryTakeMessage(ref buffer, out var message)) Dispatch(message);
                if (buffer.WrittenCount > MaxMessageBytes) break;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "Stopped reading from KeePassXC.");
        }

        if (Volatile.Read(ref _closed) != 0) return;
        Close();
        Disconnected?.Invoke();
    }

    private static bool TryTakeMessage(ref ArrayBufferWriter<byte> buffer, out JsonElement message)
    {
        message = default;
        if (buffer.WrittenCount == 0) return false;

        var reader = new Utf8JsonReader(buffer.WrittenSpan, isFinalBlock: false, default);
        if (!JsonDocument.TryParseValue(ref reader, out var document)) return false;
        using (document) message = document.RootElement.Clone();

        var rest = new ArrayBufferWriter<byte>();
        rest.Write(buffer.WrittenSpan[(int)reader.BytesConsumed..]);
        buffer.Clear();
        buffer = rest;
        return true;
    }

    private void Dispatch(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return;

        // These two arrive by themselves, including between a request and its reply.
        switch (Text(message, "action"))
        {
            case "database-locked":
                LockChanged?.Invoke(true);
                break;
            case "database-unlocked":
                LockChanged?.Invoke(false);
                break;
            default:
                _pending?.TrySetResult(message);
                break;
        }
    }

    private static byte[] CheckNonce(byte[] sent, JsonElement reply)
    {
        var expected = (byte[])sent.Clone();
        Increment(expected);
        if (Text(reply, "nonce") != Convert.ToBase64String(expected))
            throw new KeePassXcException("KeePassXC's reply doesn't belong to the request.");
        return expected;
    }

    /// <summary>Adds one, little-endian (<c>sodium_increment</c>).</summary>
    internal static void Increment(byte[] nonce)
    {
        for (var i = 0; i < nonce.Length; i++)
        {
            if (++nonce[i] != 0) return;
        }
    }

    private static byte[] Json(Action<Utf8JsonWriter> fields)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            fields(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : "";

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];
}
