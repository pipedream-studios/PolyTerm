using AwesomeAssertions;
using Moq;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>How the edit dialogs find the entry a saved reference points at (issue #646).</summary>
public sealed class CredentialEntriesTests
{
    private static readonly CredentialReference Reference = new("p", "item");

    private static readonly CredentialSummary Listed = new() { ProviderId = "p", ItemRef = "item", DisplayName = "listed" };

    private static readonly CredentialSummary Described = new() { ProviderId = "p", ItemRef = "item", DisplayName = "described" };

    private static Mock<ICredentialProvider> Provider(bool canList)
    {
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<CredentialSummary>)[Listed]);
        var lookup = provider.As<ICredentialLookup>();
        lookup.Setup(l => l.CanListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(canList);
        lookup.Setup(l => l.DescribeUnlisted(Reference)).Returns(Described);
        return provider;
    }

    [Fact]
    public async Task AStoreThatCanBeListed_IsBrowsed() =>
        (await CredentialEntries.FindAsync(Provider(canList: true).Object, Reference)).Should().BeSameAs(Listed);

    [Fact]
    public async Task AStoreThatCannotBeListed_IsAskedWhatTheReferenceSays()
    {
        var provider = Provider(canList: false);

        (await CredentialEntries.FindAsync(provider.Object, Reference)).Should().BeSameAs(Described);

        provider.Verify(p => p.BrowseAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEntryTheStoreNoLongerHas_IsNull() =>
        (await CredentialEntries.FindAsync(Provider(canList: true).Object, new CredentialReference("p", "gone")))
            .Should().BeNull();
}
