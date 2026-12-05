using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Off by default: the client IP (rate limits, audit) is the TCP peer. Behind a reverse proxy, list the proxy addresses in
/// <c>Hosting:KnownProxies</c>; only then is <c>X-Forwarded-For</c>/<c>X-Forwarded-Proto</c> from those proxies trusted.
/// </summary>
public static class ForwardedHeadersSetup
{
    public const string KnownProxiesKey = "Hosting:KnownProxies";

    public static IServiceCollection AddPlatformForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var proxies = configuration.GetSection(KnownProxiesKey).Get<string[]>() ?? [];
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
                o.KnownProxies.Add(IPAddress.Parse(proxy));
        });
        return services;
    }

    public static WebApplication UsePlatformForwardedHeaders(this WebApplication app)
    {
        if (app.Configuration.GetSection(KnownProxiesKey).Get<string[]>() is { Length: > 0 })
            app.UseForwardedHeaders();
        return app;
    }
}
