namespace PolyTerm.Engine.HostKeyPolicy;

/// <summary>
/// Asks <paramref name="inner"/> in the context of whoever is opening the session, which it's created in. Protocols
/// ask from threads of their own, FreeRDP's from one that .NET didn't even start, so without this a front end's
/// <see cref="AsyncLocal{T}"/> couldn't say which connect a question belongs to (issue #826).
/// </summary>
internal sealed class CallerContextHostKeyPolicy(IHostKeyPolicy inner) : IHostKeyPolicy
{
    private readonly ExecutionContext? _caller = ExecutionContext.Capture();

    public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default)
    {
        if (_caller is null) return inner.EvaluateAsync(key, ct); // the caller suppressed it

        Task<HostKeyDecision>? decision = null;
        ExecutionContext.Run(_caller, _ => decision = inner.EvaluateAsync(key, ct), null);
        return decision!;
    }

    public Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
        inner.GetTrustedAlgorithmsAsync(host, port, ct);
}
