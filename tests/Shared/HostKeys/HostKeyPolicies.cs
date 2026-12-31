using PolyTerm.Engine;

namespace PolyTerm.Tests.HostKeys;

/// <summary>Trusts every host key, for tests that are about something else.</summary>
internal sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
{
    public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
        Task.FromResult(HostKeyDecision.Trust);
}

/// <summary>For sessions that should never get as far as a host key, or have none. Fails if it's asked.</summary>
internal sealed class UnusedHostKeyPolicy : IHostKeyPolicy
{
    public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
        throw new InvalidOperationException("This session shouldn't evaluate a host key policy.");
}
