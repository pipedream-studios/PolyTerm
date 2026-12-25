using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>Drives <see cref="KeePassXcClient"/> against <see cref="FakeKeePassXcServer"/> over a real pipe or socket.</summary>
public sealed class KeePassXcClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<KeePassXcClient> ConnectAsync(FakeKeePassXcServer server) =>
        KeePassXcClient.ConnectAsync(server.Endpoint, NullLogger<KeePassXcClient>.Instance, Ct);

    private static async Task<(KeePassXcClient Client, KeePassXcAssociation Association)> PairAsync(FakeKeePassXcServer server)
    {
        var client = await ConnectAsync(server);
        return (client, await client.AssociateAsync(Ct));
    }

    [Fact]
    public async Task Associate_ThenTestAssociateOnANewConnection_IsAccepted()
    {
        using var server = new FakeKeePassXcServer();
        var (first, association) = await PairAsync(server);
        await first.DisposeAsync();

        await using var client = await ConnectAsync(server);

        association.Id.Should().Be("PolyTerm 1");
        (await client.TestAssociateAsync(association, Ct)).Should().BeTrue();
        (await client.GetDatabaseHashAsync(ct: Ct)).Should().Be(server.Current.Hash);
    }

    [Fact]
    public async Task TestAssociate_AfterTheUserRemovesTheKey_IsRefused_AndPairingAgainWorks()
    {
        using var server = new FakeKeePassXcServer();
        var (client, association) = await PairAsync(server);
        await using var _ = client;

        server.ForgetClients();

        (await client.TestAssociateAsync(association, Ct)).Should().BeFalse();
        var again = await client.AssociateAsync(Ct);
        (await client.TestAssociateAsync(again, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Associate_WhenTheUserCancelsInKeePassXc_SaysSo()
    {
        using var server = new FakeKeePassXcServer { AnswerAssociation = () => Task.FromResult<string?>(null) };
        await using var client = await ConnectAsync(server);

        var act = () => client.AssociateAsync(Ct);

        (await act.Should().ThrowAsync<KeePassXcException>())
            .Which.ErrorCode.Should().Be(KeePassXcError.ActionCancelledOrDenied);
    }

    [Fact]
    public async Task Associate_CancelledWhileKeePassXcWaitsForTheUser_StopsWaiting()
    {
        var asked = new TaskCompletionSource();
        var never = new TaskCompletionSource<string?>();
        using var server = new FakeKeePassXcServer();
        server.AnswerAssociation = () =>
        {
            asked.SetResult();
            return never.Task;
        };
        await using var client = await ConnectAsync(server);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var associating = client.AssociateAsync(cancel.Token);
        await asked.Task.WaitAsync(Ct);
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => associating).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => client.GetDatabaseHashAsync(ct: Ct))
            .Should().ThrowAsync<KeePassXcException>("the reply to the cancelled request could still arrive");
    }

    [Fact]
    public async Task GetLogins_ReturnsTheEntriesForTheAddress()
    {
        using var server = new FakeKeePassXcServer();
        var entry = server.Add("web server", "ssh://web.example.org", "deploy", "p}ss{word+/");
        server.Add("another", "ssh://db.example.org");
        var (client, association) = await PairAsync(server);
        await using var _ = client;

        var logins = await client.GetLoginsAsync("ssh://web.example.org:22", association, Ct);

        logins.Should().ContainSingle()
            .Which.Should().Be(new KeePassXcLogin(entry.Uuid, "web server", "deploy", "p}ss{word+/", "Root"));
    }

    [Fact]
    public async Task GetLogins_WithNoMatch_OrARefusal_ReturnsNothing()
    {
        using var server = new FakeKeePassXcServer
        {
            AnswerAccess = () => Task.FromResult(new FakeKeePassXcServer.Access(Allow: false, Remember: true)),
        };
        server.Add("web server", "ssh://web.example.org");
        var (client, association) = await PairAsync(server);
        await using var _ = client;

        (await client.GetLoginsAsync("ssh://nothing.example.org:22", association, Ct)).Should().BeEmpty();
        (await client.GetLoginsAsync("ssh://web.example.org:22", association, Ct)).Should().BeEmpty("the user refused");
        (await client.GetLoginsAsync("ssh://web.example.org:22", association, Ct)).Should().BeEmpty("the refusal is remembered");
    }

    [Fact]
    public async Task GetLogins_WhileAnotherConnectionWaitsAtTheAccessDialog_WaitsItsTurn()
    {
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource<FakeKeePassXcServer.Access>();
        using var server = new FakeKeePassXcServer();
        server.AnswerAccess = () =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        server.Add("web server", "ssh://web.example.org");
        var (first, association) = await PairAsync(server);
        await using var _ = first;
        await using var second = await ConnectAsync(server);
        await second.TestAssociateAsync(association, Ct);

        var one = first.GetLoginsAsync("ssh://web.example.org:22", association, Ct);
        await asked.Task.WaitAsync(Ct);
        var two = second.GetLoginsAsync("ssh://web.example.org:22", association, Ct);
        answer.SetResult(new(Allow: true, Remember: true));

        (await one).Should().ContainSingle();
        (await two).Should().ContainSingle("KeePassXC answers with no entries while a dialog is open");
    }

    [Fact]
    public async Task GetLogins_WithoutTestAssociateOnThisConnection_IsRefused()
    {
        using var server = new FakeKeePassXcServer();
        var (first, association) = await PairAsync(server);
        await using var _ = first;
        await using var client = await ConnectAsync(server);

        var act = () => client.GetLoginsAsync("ssh://web.example.org:22", association, Ct);

        (await act.Should().ThrowAsync<KeePassXcException>()).Which.ErrorCode.Should().Be(KeePassXcError.AssociationFailed);
    }

    [Fact]
    public async Task GetDatabaseEntries_IsNullUntilTheUserAllowsListing()
    {
        using var server = new FakeKeePassXcServer();
        var entry = server.Add("web server", "ssh://web.example.org");
        server.Current.Entries.Add(entry with { Uuid = "0000", Recycled = true });
        var (client, _) = await PairAsync(server);
        await using var disposing = client;

        (await client.GetDatabaseEntriesAsync(Ct)).Should().BeNull();

        server.AllowListing = true;

        (await client.GetDatabaseEntriesAsync(Ct)).Should()
            .Equal(new KeePassXcEntry(entry.Uuid, "web server", "ssh://web.example.org"));
    }

    [Fact]
    public async Task WhileLocked_RequestsSaySo_AndTheUnlockWindowCanBeAskedFor()
    {
        using var server = new FakeKeePassXcServer();
        await server.LockAsync();
        await using var client = await ConnectAsync(server);
        var unlocked = new TaskCompletionSource();
        client.LockChanged += locked =>
        {
            if (!locked) unlocked.TrySetResult();
        };

        var act = () => client.GetDatabaseHashAsync(triggerUnlock: true, Ct);

        (await act.Should().ThrowAsync<KeePassXcException>()).Which.ErrorCode.Should().Be(KeePassXcError.DatabaseNotOpened);
        server.UnlockRequests.Should().Be(1);

        await server.UnlockAsync();
        await unlocked.Task.WaitAsync(Ct);
        (await client.GetDatabaseHashAsync(ct: Ct)).Should().Be(server.Current.Hash);
    }

    [Fact]
    public async Task Quitting_SendsLocked_ThenDisconnects()
    {
        using var server = new FakeKeePassXcServer();
        await using var client = await ConnectAsync(server);
        var events = new List<string>();
        var gone = new TaskCompletionSource();
        client.LockChanged += locked => events.Add(locked ? "locked" : "unlocked");
        client.Disconnected += () =>
        {
            events.Add("disconnected");
            gone.TrySetResult();
        };
        await client.GetDatabaseHashAsync(ct: Ct);

        await server.QuitAsync();
        await gone.Task.WaitAsync(Ct);

        events.Should().Equal("locked", "disconnected");
    }

    [Fact]
    public async Task Connect_WithNothingListening_SaysKeePassXcIsNotRunning()
    {
        var server = new FakeKeePassXcServer();
        var endpoint = server.Endpoint;
        server.Dispose();

        var act = () => KeePassXcClient.ConnectAsync(endpoint, NullLogger<KeePassXcClient>.Instance, Ct);

        await act.Should().ThrowAsync<KeePassXcNotRunningException>();
    }

    [Fact]
    public async Task Connect_ToAKeePassXcThatDropsTheConnection_SaysItIsNotRunning()
    {
        using var server = new FakeKeePassXcServer { DropConnections = true };

        var act = () => ConnectAsync(server);

        await act.Should().ThrowAsync<KeePassXcNotRunningException>();
    }

    [Fact]
    public async Task Connect_SkipsASocketFileThatKeePassXcLeftBehind()
    {
        if (OperatingSystem.IsWindows()) return;

        using var server = new FakeKeePassXcServer();
        var stale = server.Endpoint.SocketPaths[0] + "-old";
        using (var abandoned = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            abandoned.Bind(new UnixDomainSocketEndPoint(stale));
        // .NET removes the file when it closes a bound socket, so put a plain one where it was.
        await File.WriteAllTextAsync(stale, "", Ct);

        await using var client = await KeePassXcClient.ConnectAsync(
            new(null, [stale, server.Endpoint.SocketPaths[0]]), NullLogger<KeePassXcClient>.Instance, Ct);

        (await client.GetDatabaseHashAsync(ct: Ct)).Should().Be(server.Current.Hash);
    }

    [Fact]
    public void LinuxSocketPaths_PreferTheRuntimeFolder_AndNeverASharedTempFolder()
    {
        const string name = "org.keepassxc.KeePassXC.BrowserServer";

        KeePassXcEndpoint.LinuxSocketPaths("/run/user/1000", "/home/u").Should().Equal(
            Path.Combine("/run/user/1000", "app", "org.keepassxc.KeePassXC", name),
            Path.Combine("/run/user/1000", name),
            Path.Combine("/home/u", "snap", "keepassxc", "common", name));
        KeePassXcEndpoint.LinuxSocketPaths(null, "/home/u").Should()
            .Equal(Path.Combine("/home/u", "snap", "keepassxc", "common", name));
    }

    /// <summary>Issue #751: the home folder comes back empty when it doesn't exist.</summary>
    [Fact]
    public void LinuxSocketPaths_WithoutAHomeFolder_NeverLookInTheCurrentFolder() =>
        KeePassXcEndpoint.LinuxSocketPaths("/run/user/1000", "").Should().OnlyContain(p => Path.IsPathRooted(p));

    [Fact]
    public void DefaultEndpoint_OnMacOs_IgnoresTmpDir()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var path = KeePassXcEndpoint.Default().SocketPaths.Should().ContainSingle().Subject;

        path.Should().StartWith("/var/folders/").And.EndWith("/T/org.keepassxc.KeePassXC.BrowserServer");
    }

    [Fact]
    public void Nonce_Increments_LittleEndian_WithCarry()
    {
        byte[] nonce = [0xff, 0xff, 0x00, 0x07];

        KeePassXcClient.Increment(nonce);

        nonce.Should().Equal([0x00, 0x00, 0x01, 0x07]);
    }

    // From NaCl's own tests/box.c, so the box is checked against something other than itself.
    [Fact]
    public void NaClBox_MatchesNaClsTestVector()
    {
        var aliceSecret = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var bobSecret = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        var bobPublic = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        var nonce = Convert.FromHexString("69696ee955b62b73cd62bda875fc73d68219e0036b7a0b37");
        var message = Convert.FromHexString(
            "be075fc53c81f2d5cf141316ebeb0c7b5228c52a4c62cbd44b66849b64244ffce5ecbaaf33bd751a1ac728d45e6c61296cdc3c01233561f4"
            + "1db66cce314adb310e3be8250c46f06dceea3a7fa1348057e2f6556ad6b1318a024a838f21af1fde048977eb48f59ffd4924ca1c60902e52"
            + "f0a089bc76897040e082f937763848645e0705");
        const string expected =
            "f3ffc7703f9400e52a7dfb4b3d3305d98e993b9f48681273c29650ba32fc76ce48332ea7164d96a4476fb8c531a1186ac0dfc17c98dce87b"
            + "4da7f011ec48c97271d2c20f9b928fe2270d6fb863d51738b48eeee314a7cc8ab932164548e526ae90224368517acfeabd6bb3732bc0e9da"
            + "99832b61ca01b6de56244a9e88d5f9b37973f622a43d14a6599b1f654cb45a74e355a5";

        var key = NaClBox.SharedKey(bobPublic, aliceSecret);
        var box = NaClBox.Seal(key, nonce, message);

        NaClBox.PublicKey(bobSecret).Should().Equal(bobPublic);
        Convert.ToHexStringLower(key).Should().Be("1b27556473e985d462cd51197a9a46c76009549eac6474f206c4ee0844f68389");
        Convert.ToHexStringLower(box).Should().Be(expected);
        NaClBox.Open(key, nonce, box).Should().Equal(message);

        box[^1] ^= 1;
        FluentActions.Invoking(() => NaClBox.Open(key, nonce, box)).Should().Throw<CryptographicException>();
    }

    [Fact]
    public async Task PairingStore_KeepsOnePairingForEachDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), $"polyterm-kx-{Guid.NewGuid():N}.db");
        try
        {
            var store = new KeePassXcPairingStore(path, NullLogger<KeePassXcPairingStore>.Instance);
            (await store.AnyAsync(Ct)).Should().BeFalse();

            await store.SaveAsync("one", new("first", "key1"), Ct);
            await store.SaveAsync("two", new("second", "key2"), Ct);
            await store.SaveAsync("one", new("renamed", "key3"), Ct);

            var reopened = new KeePassXcPairingStore(path, NullLogger<KeePassXcPairingStore>.Instance);
            (await reopened.FindAsync("one", Ct)).Should().Be(new KeePassXcAssociation("renamed", "key3"));
            (await reopened.FindAsync("two", Ct)).Should().Be(new KeePassXcAssociation("second", "key2"));
            (await reopened.FindAsync("three", Ct)).Should().BeNull();
            (await reopened.AnyAsync(Ct)).Should().BeTrue();

            await reopened.RemoveAllAsync(Ct);
            (await store.AnyAsync(Ct)).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Secrets_AreLeftOutOfToString()
    {
        new KeePassXcLogin("u", "n", "user", "hunter2", "g").ToString().Should().NotContain("hunter2");
        new KeePassXcAssociation("id", "the-key").ToString().Should().NotContain("the-key");
    }
}
