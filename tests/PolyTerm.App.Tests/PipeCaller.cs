using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PolyTerm.App.Tests;

/// <summary>Calls the bridge over a real pipe, one request at a time.</summary>
internal sealed class PipeCaller(NamedPipeClientStream pipe) : IDisposable
{
    private readonly StreamReader _reader = new(pipe, new UTF8Encoding(false), leaveOpen: true);
    private readonly StreamWriter _writer = new(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    private int _id;

    /// <exception cref="InvalidOperationException">The bridge answered with an error.</exception>
    public async Task<JsonElement> CallAsync(string method, object? args, CancellationToken ct)
    {
        var id = ++_id;
        await _writer.WriteLineAsync(JsonSerializer.Serialize(new { id, method, @params = args ?? new { } }).AsMemory(), ct).ConfigureAwait(false);
        var line = await _reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new EndOfStreamException();
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException(err.GetString());
        return root.GetProperty("result").Clone();
    }

    public void Dispose() => pipe.Dispose();
}

/// <summary>Disposes of each item, in order.</summary>
internal sealed class CombinedDisposable(params object[] items) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        foreach (var i in items)
        {
            if (i is IAsyncDisposable a) await a.DisposeAsync();
            else ((IDisposable)i).Dispose();
        }
    }
}
