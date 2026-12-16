using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// Real, live coverage of <see cref="OsKeychainProvider"/> against the real OS secret store, not a
/// mock: Windows Credential Manager (<c>CredWrite</c>/<c>CredRead</c>/<c>CredDelete</c>) and the macOS
/// login keychain (<see cref="MacKeychain"/>'s SecItem calls), matching this repo's precedent for
/// OS-integration tests (LinuxUsbComPortDetectorTests, BundledX11ServerTests). Skips on Linux (the
/// <c>secret-tool</c> path needs a running Secret Service), and on macOS under CI: these haven't been
/// tried on a CI runner, and without an unlocked login keychain the calls would fail or wait on an
/// access prompt nobody can answer.
/// </summary>
public sealed class OsKeychainProviderTests : IDisposable
{
    private const string SkipReason = "exercises the real OS keychain - only run on Windows, and on macOS outside CI.";

    /// <summary>Whether the real keychain is reachable here - see the class summary for why macOS CI and Linux are excluded.</summary>
    internal static bool CanRun =>
        OperatingSystem.IsWindows()
        || (OperatingSystem.IsMacOS() && !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase));

    private readonly List<string> _writtenTargets = [];

    /// <summary>A fresh, unique target per test so parallel runs (and repeated local runs) never collide on the same real Credential Manager entry.</summary>
    private string UniqueTarget()
    {
        var target = $"PolyTerm-Test/{Guid.NewGuid():N}";
        _writtenTargets.Add(target);
        return target;
    }

    public void Dispose()
    {
        if (!CanRun) return;
        foreach (var target in _writtenTargets)
            OsKeychainProvider.DeleteAsync(target).GetAwaiter().GetResult(); // idempotent - safe even if a test already deleted it itself
    }

    [Fact]
    public async Task WriteAsync_ThenResolveAsync_RoundTripsTheRealSecret()
    {
        Assert.SkipUnless(CanRun, SkipReason);

        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var target = UniqueTarget();

        var reference = await provider.WriteAsync(target, "alice", "s3cr3t-value", TestContext.Current.CancellationToken);
        using var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken);

        material.Username.Should().Be("alice");
        System.Text.Encoding.UTF8.GetString(material.Secret!).Should().Be("s3cr3t-value");
    }

    [Fact]
    public async Task DeleteAsync_ThenResolveAsync_ReturnsNoSecret()
    {
        Assert.SkipUnless(CanRun, SkipReason);

        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var target = UniqueTarget();
        var reference = await provider.WriteAsync(target, "bob", "another-secret", TestContext.Current.CancellationToken);

        await OsKeychainProvider.DeleteAsync(target, TestContext.Current.CancellationToken);

        using var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken);
        material.Secret.Should().BeNull("the entry was just deleted - nothing should resolve");
    }

    [Fact]
    public async Task DeleteAsync_ThroughTheWriterInterface_RemovesTheEntry()
    {
        Assert.SkipUnless(CanRun, SkipReason);

        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        ICredentialWriter writer = provider;
        var target = UniqueTarget();
        var reference = await writer.WriteAsync(target, "dave", "yet-another-secret", TestContext.Current.CancellationToken);

        await writer.DeleteAsync(target, TestContext.Current.CancellationToken);

        using var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken);
        material.Secret.Should().BeNull("the writer interface's delete should remove the entry the same way the static one does");
    }

    [Fact]
    public async Task DeleteAsync_OnATargetThatWasNeverWritten_IsASafeNoOp()
    {
        Assert.SkipUnless(CanRun, SkipReason);

        var act = async () => await OsKeychainProvider.DeleteAsync(UniqueTarget());

        await act.Should().NotThrowAsync("deleting a nonexistent keychain entry should be idempotent, not an error");
    }

    [Fact]
    public async Task WriteAsync_TwiceToTheSameTarget_OverwritesRatherThanDuplicating()
    {
        Assert.SkipUnless(CanRun, SkipReason);

        var provider = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        var target = UniqueTarget();

        await provider.WriteAsync(target, "carol", "first-value", TestContext.Current.CancellationToken);
        var reference = await provider.WriteAsync(target, "carol", "second-value", TestContext.Current.CancellationToken);
        using var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken);

        System.Text.Encoding.UTF8.GetString(material.Secret!).Should().Be("second-value");
    }
}
