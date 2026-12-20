using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary><see cref="KeePassXcWatcher"/> (issue #656), against the fake KeePassXC.</summary>
public sealed class KeePassXcWatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (KeePassXcWatcher Watcher, ChannelReader<bool> Changes) Watch(FakeKeePassXcServer server)
    {
        var changes = Channel.CreateUnbounded<bool>();
        var watcher = new KeePassXcWatcher(server.Endpoint, NullLogger<KeePassXcClient>.Instance);
        watcher.Changed += () => changes.Writer.TryWrite(true);
        return (watcher, changes.Reader);
    }

    private static async Task NextAsync(ChannelReader<bool> changes) =>
        await changes.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

    [Fact]
    public async Task LockingAndUnlocking_AreHeard()
    {
        using var server = new FakeKeePassXcServer();
        var (watcher, changes) = Watch(server);
        await using var _ = watcher;
        await watcher.WatchAsync(Ct);

        await server.LockAsync();
        await NextAsync(changes);
        await server.UnlockAsync();
        await NextAsync(changes);
    }

    [Fact]
    public async Task AClosedConnection_IsHeard_AndWatchingAgainReconnects()
    {
        using var server = new FakeKeePassXcServer();
        var (watcher, changes) = Watch(server);
        await using var _ = watcher;
        await watcher.WatchAsync(Ct);

        server.Disconnect();
        await NextAsync(changes);
        await watcher.WatchAsync(Ct);

        await server.LockAsync();
        await NextAsync(changes);
    }

    [Fact]
    public async Task WatchingTwice_HearsEachChangeOnce()
    {
        using var server = new FakeKeePassXcServer();
        var (watcher, changes) = Watch(server);
        await using var _ = watcher;

        await watcher.WatchAsync(Ct);
        await watcher.WatchAsync(Ct);
        await server.LockAsync();
        await NextAsync(changes);
        await server.UnlockAsync();
        await NextAsync(changes);

        changes.TryRead(out var _).Should().BeFalse();
    }

    [Fact]
    public async Task WithKeePassXcNotRunning_WatchingDoesNotThrow()
    {
        using var server = new FakeKeePassXcServer();
        var (watcher, _) = Watch(server);
        server.Dispose();
        await using var owned = watcher;

        await watcher.Invoking(w => w.WatchAsync(Ct)).Should().NotThrowAsync();
    }
}
