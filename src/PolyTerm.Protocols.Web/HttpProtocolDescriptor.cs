using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.Web;

/// <summary>Describes the plain-HTTP protocol.</summary>
public sealed class HttpProtocolDescriptor(ILoggerFactory loggerFactory) : WebProtocolDescriptor(loggerFactory)
{
    public override string Id => "http";
    public override string DisplayName => "HTTP";
    public override string Icon => "🌐";
    public override int DefaultPort => 80;
}
