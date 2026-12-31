using Microsoft.Extensions.DependencyInjection;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>DI registration for the FreeRDP-backed RDP protocol module (issue #67).</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Registers <see cref="RdpFreerdpProtocolDescriptor"/> as an <see cref="IProtocolDescriptor"/>.</summary>
    public static IServiceCollection AddPolyTermRdpFreerdp(this IServiceCollection services)
    {
        services.AddSingleton<IProtocolDescriptor, RdpFreerdpProtocolDescriptor>();
        return services;
    }
}
