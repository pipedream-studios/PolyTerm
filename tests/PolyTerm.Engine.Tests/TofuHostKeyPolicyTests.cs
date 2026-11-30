using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.Engine;
using PolyTerm.Engine.HostKeyPolicy;
using PolyTerm.Engine.Storage;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class TofuHostKeyPolicyTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"polyterm-hostkeys-{Guid.NewGuid():N}.db");
    private readonly HostKeyStore _store;

    public TofuHostKeyPolicyTests() => _store = new HostKeyStore(_dbPath, NullLogger<HostKeyStore>.Instance);

    public void Dispose()
    {
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_dbPath) + "*"))
            try { File.Delete(f); } catch (IOException) { }
    }

    private static HostKeyInfo Key(string fingerprint, string algorithm = "ssh-ed25519", bool systemTrusted = false) => new()
    {
        Host = "example.test", Port = 22, Algorithm = algorithm,
        FingerprintSha256 = fingerprint, KeyBytes = [1, 2, 3], IsSystemTrusted = systemTrusted,
    };

    private TofuHostKeyPolicy PolicyWith(HostKeyChangeChoice? choice, out Mock<IHostKeyChangePrompt>? prompt)
    {
        prompt = null;
        if (choice is null)
            return new TofuHostKeyPolicy(_store, NullLogger<TofuHostKeyPolicy>.Instance);

        prompt = new Mock<IHostKeyChangePrompt>();
        prompt.Setup(p => p.AskAsync(It.IsAny<HostKeyChangeInfo>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(choice.Value);
        return new TofuHostKeyPolicy(_store, NullLogger<TofuHostKeyPolicy>.Instance, prompt.Object);
    }

    private async Task SeedAsync() => await _store.TrustAsync(Key("OLD"));

    /// <summary>The one record's fingerprint; the test fails if there's more or less than one.</summary>
    private async Task<string> StoredFingerprintAsync() => (await StoredAsync()).Should().ContainSingle().Which.Fingerprint;

    private Task<IReadOnlyList<HostKeyRecord>> StoredAsync() =>
        _store.FindForHostAsync("example.test", 22, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ChangedKey_WithoutPrompt_ReturnsPromptAndKeepsStoredKey()
    {
        await SeedAsync();
        var decision = await PolicyWith(null, out _).EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Prompt);
        (await StoredFingerprintAsync()).Should().Be("OLD");
    }

    [Fact]
    public async Task ChangedKey_PromptShowsKnownAndNewKey()
    {
        await SeedAsync();
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);
        await policy.EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        prompt!.Verify(p => p.AskAsync(
            It.Is<HostKeyChangeInfo>(i => i.KnownFingerprint == "OLD" && i.NewFingerprintSha256 == "NEW" && i.Host == "example.test"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ChangedKey_Disconnect_RejectsAndKeepsStoredKey()
    {
        await SeedAsync();
        var decision = await PolicyWith(HostKeyChangeChoice.Disconnect, out _).EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Reject);
        (await StoredFingerprintAsync()).Should().Be("OLD");
    }

    [Fact]
    public async Task ChangedKey_TrustOnce_TrustsButKeepsStoredKey()
    {
        await SeedAsync();
        var decision = await PolicyWith(HostKeyChangeChoice.TrustOnce, out _).EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        (await StoredFingerprintAsync()).Should().Be("OLD");
    }

    [Fact]
    public async Task ChangedKey_TrustPermanently_TrustsAndReplacesStoredKey()
    {
        await SeedAsync();
        var decision = await PolicyWith(HostKeyChangeChoice.TrustPermanently, out _).EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        (await StoredFingerprintAsync()).Should().Be("NEW");
    }

    [Fact]
    public async Task SystemTrustedKey_ThatDiffersFromTheRecordedOne_IsTrustedWithoutAskingAndReplacesIt()
    {
        await SeedAsync();
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        var decision = await policy.EvaluateAsync(Key("RENEWED", systemTrusted: true), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        prompt!.Verify(p => p.AskAsync(It.IsAny<HostKeyChangeInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        (await StoredFingerprintAsync()).Should().Be("RENEWED");
    }

    /// <summary>It has to be recorded, or a key nothing vouches for would later count as the first one seen.</summary>
    [Fact]
    public async Task SystemTrustedKey_SeenFirst_MakesALaterUntrustedOneAChangedKey()
    {
        var policy = PolicyWith(null, out _);
        await policy.EvaluateAsync(Key("FROM-A-CA", systemTrusted: true), TestContext.Current.CancellationToken);

        var decision = await policy.EvaluateAsync(Key("SELF-SIGNED"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Prompt);
    }

    [Fact]
    public async Task UnchangedKey_NeverPrompts()
    {
        await SeedAsync();
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);
        var decision = await policy.EvaluateAsync(Key("OLD"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        prompt!.Verify(p => p.AskAsync(It.IsAny<HostKeyChangeInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Issue #432: this used to count as the first key seen, and was trusted and saved.</summary>
    [Fact]
    public async Task AKeyOfAnotherType_FromAKnownHost_IsAChangedKey()
    {
        await SeedAsync();
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        var decision = await policy.EvaluateAsync(Key("NEW", "ssh-rsa"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Reject);
        prompt!.Verify(p => p.AskAsync(
            It.Is<HostKeyChangeInfo>(i => i.Algorithm == "ssh-rsa" && i.KnownAlgorithm == "ssh-ed25519" && i.KnownFingerprint == "OLD"),
            It.IsAny<CancellationToken>()), Times.Once);
        (await StoredFingerprintAsync()).Should().Be("OLD");
    }

    [Fact]
    public async Task AKeyOfAnotherType_WithoutPrompt_IsNotTrustedOrSaved()
    {
        await SeedAsync();

        var decision = await PolicyWith(null, out _).EvaluateAsync(Key("NEW", "ssh-rsa"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Prompt);
        (await StoredFingerprintAsync()).Should().Be("OLD");
    }

    [Fact]
    public async Task AnyOfSeveralSavedKeys_IsTrusted()
    {
        await SeedAsync();
        await _store.TrustAsync(Key("RSA", "ssh-rsa"), TestContext.Current.CancellationToken);

        foreach (var key in new[] { Key("OLD"), Key("RSA", "ssh-rsa") })
            (await PolicyWith(null, out _).EvaluateAsync(key, TestContext.Current.CancellationToken))
                .Should().Be(HostKeyDecision.Trust);
    }

    /// <summary>Earlier versions recorded an RSA key under whichever signature name was negotiated.</summary>
    [Fact]
    public async Task TheSameKey_RecordedUnderAnotherAlgorithmName_IsTrustedWithoutASecondRecord()
    {
        await _store.TrustAsync(Key("RSA", "rsa-sha2-512"), TestContext.Current.CancellationToken);

        var decision = await PolicyWith(null, out _).EvaluateAsync(Key("RSA", "ssh-rsa"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        (await StoredAsync()).Should().ContainSingle().Which.Algorithm.Should().Be("rsa-sha2-512");
    }

    [Fact]
    public async Task OfSeveralSavedKeys_TheDialogGetsThePresentedTypes()
    {
        await _store.TrustAsync(Key("RSA", "rsa-sha2-512"), TestContext.Current.CancellationToken);
        await SeedAsync(); // seen after the RSA one
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        await policy.EvaluateAsync(Key("NEW", "ssh-rsa"), TestContext.Current.CancellationToken);

        prompt!.Verify(p => p.AskAsync(It.Is<HostKeyChangeInfo>(i => i.KnownFingerprint == "RSA"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OfSeveralSavedKeys_NoneOfThePresentedType_TheDialogGetsTheLastSeen()
    {
        await _store.TrustAsync(Key("RSA", "ssh-rsa"), TestContext.Current.CancellationToken);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await SeedAsync();
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        await policy.EvaluateAsync(Key("NEW", "ecdsa-sha2-nistp256"), TestContext.Current.CancellationToken);

        prompt!.Verify(p => p.AskAsync(It.Is<HostKeyChangeInfo>(i => i.KnownFingerprint == "OLD"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrustPermanently_ForgetsTheHostsOtherSshKeys_ButNotItsCertificate()
    {
        await SeedAsync();
        await _store.TrustAsync(Key("RSA", "ssh-rsa"), TestContext.Current.CancellationToken);
        await _store.TrustAsync(Key("CERT", HostKeyInfo.TlsCertificateAlgorithm), TestContext.Current.CancellationToken);

        await PolicyWith(HostKeyChangeChoice.TrustPermanently, out _)
            .EvaluateAsync(Key("NEW", "ecdsa-sha2-nistp256"), TestContext.Current.CancellationToken);

        (await StoredAsync()).Select(r => r.Fingerprint).Should().BeEquivalentTo("NEW", "CERT");
        (await PolicyWith(null, out _).EvaluateAsync(Key("OLD"), TestContext.Current.CancellationToken))
            .Should().Be(HostKeyDecision.Prompt);
    }

    [Fact]
    public async Task TrustPermanently_ForACertificate_LeavesSshKeys()
    {
        await SeedAsync();
        await _store.TrustAsync(Key("CERT", HostKeyInfo.TlsCertificateAlgorithm), TestContext.Current.CancellationToken);

        await PolicyWith(HostKeyChangeChoice.TrustPermanently, out _)
            .EvaluateAsync(Key("CRT2", HostKeyInfo.TlsCertificateAlgorithm), TestContext.Current.CancellationToken);

        (await StoredAsync()).Select(r => r.Fingerprint).Should().BeEquivalentTo("OLD", "CRT2");
    }

    /// <summary>One port can serve SSH one day and RDP another; neither says anything about the other.</summary>
    [Theory]
    [InlineData("ssh-ed25519", HostKeyInfo.TlsCertificateAlgorithm)]
    [InlineData(HostKeyInfo.TlsCertificateAlgorithm, "ssh-ed25519")]
    public async Task SshKeysAndCertificates_DontCountAgainstEachOther(string saved, string presented)
    {
        // Valid base64, as a certificate's fingerprint has to be to be shown.
        await _store.TrustAsync(Key("KEY1", saved), TestContext.Current.CancellationToken);

        var decision = await PolicyWith(null, out _).EvaluateAsync(Key("KEY2", presented), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        (await StoredAsync()).Should().HaveCount(2);
    }

    // What 1.0.4 and earlier saved for these key bytes (issue #431), and what's presented for them now.
#pragma warning disable CA5351 // Reproducing the old records.
    private static string SavedByAnEarlierVersion(byte[] keyBytes) => Convert.ToBase64String(MD5.HashData(keyBytes));
#pragma warning restore CA5351

    [Theory]
    [InlineData("ssh-ed25519", "ssh-ed25519")]
    [InlineData("rsa-sha2-512", "ssh-rsa")]
    [InlineData("ssh-ed25519-cert-v01@openssh.com", "ssh-ed25519")]
    public async Task AnUnchangedKeySavedAsMd5_IsTrustedWithoutAsking_AndUpgraded(string savedAs, string presentedAs)
    {
        await _store.TrustAsync(Key(SavedByAnEarlierVersion([1, 2, 3]), savedAs), TestContext.Current.CancellationToken);
        var firstSeen = (await StoredAsync()).Single().FirstSeenAt;
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        var decision = await policy.EvaluateAsync(Key("SHA256-OF-IT", presentedAs), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Trust);
        prompt!.Verify(p => p.AskAsync(It.IsAny<HostKeyChangeInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        var record = (await StoredAsync()).Should().ContainSingle().Which;
        record.Fingerprint.Should().Be("SHA256-OF-IT");
        record.FirstSeenAt.Should().Be(firstSeen);
    }

    [Fact]
    public async Task AKeySavedAsMd5UnderTwoNames_HasBothRecordsUpgraded()
    {
        var md5 = SavedByAnEarlierVersion([1, 2, 3]);
        await _store.TrustAsync(Key(md5, "rsa-sha2-256"), TestContext.Current.CancellationToken);
        await _store.TrustAsync(Key(md5, "rsa-sha2-512"), TestContext.Current.CancellationToken);

        await PolicyWith(null, out _).EvaluateAsync(Key("SHA256-OF-IT", "ssh-rsa"), TestContext.Current.CancellationToken);

        (await StoredAsync()).Select(r => r.Fingerprint).Should().Equal("SHA256-OF-IT", "SHA256-OF-IT");
    }

    [Fact]
    public async Task AChangedKeyOnAHostSavedAsMd5_Prompts_WithTheMd5AsTheKnownOne()
    {
        var md5 = SavedByAnEarlierVersion([9, 9, 9]);
        await _store.TrustAsync(Key(md5), TestContext.Current.CancellationToken);
        var policy = PolicyWith(HostKeyChangeChoice.Disconnect, out var prompt);

        var decision = await policy.EvaluateAsync(Key("NEW"), TestContext.Current.CancellationToken);

        decision.Should().Be(HostKeyDecision.Reject);
        prompt!.Verify(p => p.AskAsync(It.Is<HostKeyChangeInfo>(i => i.KnownFingerprint == md5),
            It.IsAny<CancellationToken>()), Times.Once);
        (await StoredFingerprintAsync()).Should().Be(md5);
    }

    [Fact]
    public async Task TrustedAlgorithms_AreThoseOnRecordForThatHostAndPort()
    {
        await SeedAsync();
        await _store.TrustAsync(Key("RSA", "rsa-sha2-512"), TestContext.Current.CancellationToken);
        var policy = PolicyWith(null, out _);

        (await policy.GetTrustedAlgorithmsAsync("example.test", 22, TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo("ssh-ed25519", "rsa-sha2-512");
        (await policy.GetTrustedAlgorithmsAsync("example.test", 2222, TestContext.Current.CancellationToken))
            .Should().BeEmpty();
    }
}
