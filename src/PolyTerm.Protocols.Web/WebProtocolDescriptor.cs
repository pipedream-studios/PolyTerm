using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Web;

/// <summary>What HTTP and HTTPS share: the profile's URL is embedded in a browser tab by default. <see cref="Id"/> is also the URL's scheme.</summary>
public abstract class WebProtocolDescriptor(ILoggerFactory loggerFactory) : IProtocolDescriptor
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract string Icon { get; }
    public abstract int DefaultPort { get; }

    public SurfaceKind Surface => SurfaceKind.WebView;
    public ProtocolCapabilities Capabilities => ProtocolCapabilities.WebContent;

    public SettingsSchema Settings { get; } = new()
    {
        Fields =
        [
            new() { Key = "openExternally", DisplayName = "Open in external browser instead", Type = SettingsFieldType.Boolean,
                    Description = "Opens this connection in your default web browser instead of an embedded tab.",
                    Default = JsonSerializer.SerializeToElement(false) },
        ]
    };

    public IProtocolSession CreateSession(SessionContext ctx) =>
        new WebSession(ctx, Id, loggerFactory.CreateLogger<WebSession>());
}
