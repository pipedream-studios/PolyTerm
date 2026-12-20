using System.Text;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Storage;

namespace PolyTerm.Engine.Credentials;

/// <summary>
/// Credential provider for a running KeePassXC, through its browser integration (issue #655). PolyTerm only sees the
/// entries KeePassXC hands it for a URL, after the user allows it there.
/// <para>
/// It can always look entries up by URL. It can only list them all when the user has turned that on in KeePassXC, and
/// that list has no usernames.
/// </para>
/// </summary>
internal sealed class KeePassXcProvider : ICredentialProvider, ICredentialLookup, ICredentialMatcher
{
    public const string Id = "keepassxc";

    private readonly KeePassXcEndpoint _endpoint;
    private readonly KeePassXcPairingStore _pairings;
    private readonly ILogger<KeePassXcProvider> _logger;
    private readonly ILogger<KeePassXcClient> _clientLogger;

    public KeePassXcProvider(KeePassXcEndpoint endpoint, KeePassXcPairingStore pairings,
        ILogger<KeePassXcProvider> logger, ILogger<KeePassXcClient> clientLogger)
    {
        _endpoint = endpoint;
        _pairings = pairings;
        _logger = logger;
        _clientLogger = clientLogger;
    }

    public string ProviderId => Id;

    public string DisplayName => "KeePassXC";

    public string ListingHint =>
        "To see every entry, turn on \"Allow limited access to all entries\" in KeePassXC " +
        $"({KeePassXcEndpoint.SettingsMenu} → Browser Integration → Advanced).";

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            return await RunAsync(_ => Task.FromResult(true), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "KeePassXC isn't usable.");
            return false;
        }
    }

    /// <summary>False also when KeePassXC can't be asked, so a saved entry is still named from its reference.</summary>
    public async Task<bool> CanListAsync(CancellationToken ct = default)
    {
        try
        {
            return await RunAsync(
                async s => await s.Client.GetDatabaseEntriesAsync(ct).ConfigureAwait(false) is not null, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "KeePassXC can't list its entries.");
            return false;
        }
    }

    /// <summary>
    /// Every entry, or none if KeePassXC doesn't allow listing. One without a URL can't be asked for later, so it
    /// can't be picked. (Asking KeePassXC 2.8.0 for it by UUID instead makes it crash, issue #501.)
    /// </summary>
    public Task<IReadOnlyList<CredentialSummary>> BrowseAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<CredentialSummary>>(async s =>
        {
            var entries = await s.Client.GetDatabaseEntriesAsync(ct).ConfigureAwait(false) ?? [];
            return entries.Select(e => new CredentialSummary
            {
                ProviderId = Id,
                ItemRef = new KeePassXcReference(e.Uuid, e.Url).ItemRef,
                DisplayName = e.Title,
                Location = e.Url.Length == 0 ? null : e.Url,
                UnavailableReason = e.Url.Length == 0 ? "Add a URL to this entry in KeePassXC to use it." : null,
            }).ToList();
        }, ct);

    /// <summary>
    /// The entries for <paramref name="address"/>, and for <c>https://</c> its host, which is how KeePassXC finds an
    /// entry whose URL is only the host name. The passwords that come with them are dropped.
    /// </summary>
    public Task<IReadOnlyList<CredentialSummary>> LookUpAsync(string address, CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<CredentialSummary>>(async s =>
        {
            var found = new List<CredentialSummary>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var url in AddressesToAsk(address))
            {
                var logins = await s.Client.GetLoginsAsync(url, s.Association, ct).ConfigureAwait(false);
                found.AddRange(logins.Where(l => seen.Add(l.Uuid)).Select(l => new CredentialSummary
                {
                    ProviderId = Id,
                    ItemRef = new KeePassXcReference(l.Uuid, url).ItemRef,
                    DisplayName = l.Name,
                    Username = l.Username,
                    Location = l.Group,
                }));
            }

            return found;
        }, ct);

    public CredentialSummary DescribeUnlisted(CredentialReference reference) => new()
    {
        ProviderId = Id,
        ItemRef = reference.ItemRef,
        DisplayName = KeePassXcReference.Parse(reference.ItemRef) is { } saved ? $"entry for {saved.Url}" : "entry",
    };

    /// <summary>By UUID: the URL saved depends on how the entry was picked.</summary>
    public bool IsSameItem(CredentialReference saved, CredentialSummary listed) =>
        KeePassXcReference.Parse(saved.ItemRef)?.Uuid is { } uuid && uuid == KeePassXcReference.Parse(listed.ItemRef)?.Uuid;

    /// <exception cref="VaultUnavailableException">KeePassXC isn't paired, isn't running, is locked, or turned down the pairing.</exception>
    /// <exception cref="InvalidOperationException">KeePassXC didn't return the entry.</exception>
    public async Task<CredentialMaterial> ResolveAsync(CredentialReference reference, CancellationToken ct = default)
    {
        var saved = KeePassXcReference.Parse(reference.ItemRef)
            ?? throw new InvalidOperationException("This KeePassXC credential can't be read: pick the entry again.");

        return await RunAsync(async s =>
        {
            var logins = await s.Client.GetLoginsAsync(saved.LookupUrl, s.Association, ct).ConfigureAwait(false);
            var login = logins.FirstOrDefault(l => l.Uuid == saved.Uuid)
                ?? throw new InvalidOperationException(
                    $"KeePassXC didn't return the entry for {saved.LookupUrl}. Access may have been refused there, " +
                    "or the entry was removed or its URL changed.");
            return new CredentialMaterial
            {
                Username = login.Username,
                Secret = login.Password.Length > 0 ? Encoding.UTF8.GetBytes(login.Password) : null,
            };
        }, ct).ConfigureAwait(false);
    }

    private static IEnumerable<string> AddressesToAsk(string address)
    {
        yield return address;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.Scheme != Uri.UriSchemeHttps)
            yield return $"https://{uri.Host}";
    }

    private Task<T> RunAsync<T>(Func<KeePassXcSession, Task<T>> use, CancellationToken ct) =>
        KeePassXcSession.RunAsync(_endpoint, _pairings, _clientLogger, use, ct);
}
