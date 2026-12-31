using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.Web;

/// <summary>Describes the HTTPS protocol.</summary>
public sealed class HttpsProtocolDescriptor(ILoggerFactory loggerFactory) : WebProtocolDescriptor(loggerFactory)
{
    public override string Id => "https";
    public override string DisplayName => "HTTPS";

    /// <summary>A shield, because a padlock looks nearly the same as SSH's own icon at sidebar size.</summary>
    public override string Icon => "🛡️";
    public override int DefaultPort => 443;
}
