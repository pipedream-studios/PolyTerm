using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// What's particular to <see cref="KeePassXcProvider"/> (issue #655): finding entries by URL and picking by UUID.
/// What every vault must do is in the app's shared vault tests.
/// </summary>
public sealed class KeePassXcProviderTests : IDisposable
{
    private readonly FakeKeePassXcServer _server = new();
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"polyterm-kx-{Guid.NewGuid():N}.db");
    private readonly KeePassXcPairingStore _pairings;
    private readonly KeePassXcProvider _provider;

    public KeePassXcProviderTests()
    {
        _pairings = new(_databasePath, NullLogger<KeePassXcPairingStore>.Instance);
        _provider = new(_server.Endpoint, _pairings, NullLogger<KeePassXcProvider>.Instance,
            NullLogger<KeePassXcClient>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _server.Dispose();
        File.Delete(_databasePath);
    }

    private async Task PairAsync()
    {
        await using var client = await KeePassXcClient.ConnectAsync(
            _server.Endpoint, NullLogger<KeePassXcClient>.Instance, Ct);
        var association = await client.AssociateAsync(Ct);
        await _pairings.SaveAsync(_server.Current.Hash, association, Ct);
    }

    private static CredentialReference Reference(string uuid, string url) => new(KeePassXcProvider.Id, $"{uuid} {url}");

    private async Task<(string? Username, string Password)> ResolveAsync(CredentialReference reference)
    {
        using var material = await _provider.ResolveAsync(reference, Ct);
        return (material.Username, Encoding.UTF8.GetString(material.Secret!));
    }

    [Fact]
    public async Task Listing_WhenAllowed_GivesEveryEntry_AndGreysOutOneWithoutAUrl()
    {
        var web = _server.Add("web", "ssh://web.example.org");
        var bare = _server.Add("no url", "");
        _server.AllowListing = true;
        await PairAsync();

        (await _provider.CanListAsync(Ct)).Should().BeTrue();
        var listed = await _provider.BrowseAsync(Ct);

        listed.Select(i => (i.DisplayName, i.ItemRef, i.Location, i.CanPick)).Should().Equal(
            ("web", $"{web.Uuid} ssh://web.example.org", "ssh://web.example.org", true),
            ("no url", $"{bare.Uuid} ", null, false));
        listed[1].UnavailableReason.Should().Contain("URL");
        _server.Lookups.Should().BeEmpty("listing asks for no passwords");
    }

    [Fact]
    public async Task Listing_WhenNotAllowed_IsNotOffered()
    {
        _server.Add("web", "ssh://web.example.org");
        await PairAsync();

        (await _provider.CanListAsync(Ct)).Should().BeFalse();
        (await _provider.BrowseAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task LookingUp_AlsoAsksForTheHostAlone_AndListsEachEntryOnce()
    {
        var ssh = _server.Add("by ssh", "ssh://host:22", "alice");
        var bare = _server.Add("by host", "host", "bob");
        await PairAsync();

        var found = await _provider.LookUpAsync("ssh://host:22", Ct);

        _server.Lookups.Should().Equal("ssh://host:22", "https://host");
        found.Select(i => (i.DisplayName, i.Username, i.ItemRef)).Should().Equal(
            ("by ssh", "alice", $"{ssh.Uuid} ssh://host:22"),
            ("by host", "bob", $"{bare.Uuid} https://host"));
    }

    [Theory]
    [InlineData("https://host", "https://host")]
    [InlineData("rdp://[2001:db8::1]:3389", "rdp://[2001:db8::1]:3389,https://[2001:db8::1]")]
    public async Task LookingUp_AsksForTheRightAddresses(string address, string asked)
    {
        await PairAsync();

        (await _provider.LookUpAsync(address, Ct)).Should().BeEmpty();

        _server.Lookups.Should().Equal(asked.Split(','));
    }

    [Theory]
    [InlineData("ssh://prod:22", "ssh://prod:22")]
    [InlineData("prod", "https://prod")]
    public async Task Resolving_LooksUpTheSavedUrl_AndTakesTheEntryWithTheSavedUuid(string url, string asked)
    {
        _server.Add("other", url, "other", "wrong");
        var entry = _server.Add("mine", url, "alice", "s3cret");
        await PairAsync();

        (await ResolveAsync(Reference(entry.Uuid, url))).Should().Be(("alice", "s3cret"));

        _server.Lookups.Should().Equal(asked);
    }

    [Fact]
    public async Task Resolving_AnEntryKeePassXcDoesNotReturn_SaysWhy()
    {
        var entry = _server.Add("mine", "ssh://prod");
        _server.AnswerAccess = () => Task.FromResult(new FakeKeePassXcServer.Access(Allow: false));
        await PairAsync();

        var act = () => ResolveAsync(Reference(entry.Uuid, "ssh://prod"));

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*ssh://prod*refused*");
    }

    [Fact]
    public async Task Resolving_WithAnotherDatabaseInFront_SaysItIsNotPaired()
    {
        var entry = _server.Add("mine", "ssh://prod");
        await PairAsync();
        _server.Current = new FakeKeePassXcServer.Database("another");

        var act = () => ResolveAsync(Reference(entry.Uuid, "ssh://prod"));

        (await act.Should().ThrowAsync<VaultUnavailableException>()).Which.Problem.Should().Be(VaultProblem.NotPaired);
    }

    [Fact]
    public void AListedEntry_IsTheSavedOne_WhenTheUuidsMatch()
    {
        var saved = Reference("abc", "ssh://host:22");
        CredentialSummary Listed(string itemRef) =>
            new() { ProviderId = KeePassXcProvider.Id, ItemRef = itemRef, DisplayName = "x" };

        _provider.IsSameItem(saved, Listed("abc host")).Should().BeTrue();
        _provider.IsSameItem(saved, Listed("def ssh://host:22")).Should().BeFalse();
        _provider.IsSameItem(Reference("abc", "x") with { ItemRef = "nonsense" }, Listed("nonsense")).Should().BeFalse();
    }
}
