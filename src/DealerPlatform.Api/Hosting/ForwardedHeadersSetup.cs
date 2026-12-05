using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Off by default: the client IP (rate limits, audit) is the TCP peer. Behind a reverse proxy or load balancer, list the proxy
/// addresses in <c>Hosting:KnownProxies</c> and/or their CIDR ranges in <c>Hosting:KnownNetworks</c> (for example
/// <c>10.0.0.0/8</c>); only then is <c>X-Forwarded-For</c>/<c>X-Forwarded-Proto</c> from those peers trusted. Outside Development
/// the API logs one startup warning when neither is set and <c>Hosting:NoProxy</c> is not <c>true</c>: behind a proxy every client
/// would otherwise share the proxy's IP, and the per-IP rate limits would treat them as one client (ruling R17). A malformed entry
/// fails startup with a message naming the setting.
/// </summary>
public static partial class ForwardedHeadersSetup
{
    public const string KnownProxiesKey = "Hosting:KnownProxies";

    public const string KnownNetworksKey = "Hosting:KnownNetworks";

    /// <summary>Set to <c>true</c> when the API is reached directly (no proxy): silences the startup warning.</summary>
    public const string NoProxyKey = "Hosting:NoProxy";

    public static IServiceCollection AddPlatformForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var proxies = Parse(configuration, KnownProxiesKey, IPAddress.Parse);
        var networks = Parse(configuration, KnownNetworksKey, System.Net.IPNetwork.Parse);
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
                o.KnownProxies.Add(proxy);
            foreach (var network in networks)
                o.KnownIPNetworks.Add(network);
        });
        return services;
    }

    public static WebApplication UsePlatformForwardedHeaders(this WebApplication app)
    {
        if (HasTrustedProxies(app.Configuration))
            app.UseForwardedHeaders();
        else
            WarnIfNoProxyConfigured(app.Configuration, app.Environment, app.Logger);
        return app;
    }

    /// <summary>Logs the R17 warning (once, at startup) outside Development when no proxy is trusted and none is declared absent.</summary>
    public static void WarnIfNoProxyConfigured(IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        if (environment.IsDevelopment() || HasTrustedProxies(configuration) || configuration.GetValue<bool>(NoProxyKey))
            return;
        LogNoProxy(logger, KnownProxiesKey, KnownNetworksKey, NoProxyKey);
    }

    private static bool HasTrustedProxies(IConfiguration configuration) =>
        configuration.GetSection(KnownProxiesKey).Get<string[]>() is { Length: > 0 }
        || configuration.GetSection(KnownNetworksKey).Get<string[]>() is { Length: > 0 };

    // The message names the setting and the entry's position; the entries are addresses, not secrets, but stay out of it anyway.
    private static List<T> Parse<T>(IConfiguration configuration, string key, Func<string, T> parse)
    {
        var entries = configuration.GetSection(key).Get<string[]>() ?? [];
        var parsed = new List<T>(entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            try
            {
                parsed.Add(parse(entries[i].Trim()));
            }
            catch (FormatException)
            {
                throw new InvalidOperationException($"Setting '{key}:{i}' is not valid: {(key == KnownNetworksKey ? "expected CIDR notation such as 10.0.0.0/8" : "expected an IP address")}.");
            }
        }
        return parsed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No trusted proxy is configured ({ProxiesKey} / {NetworksKey}): behind a load balancer every client appears with the balancer's IP and shares its per-IP rate limits. Configure the proxies, or set {NoProxyKey}=true if clients connect directly.")]
    private static partial void LogNoProxy(ILogger logger, string proxiesKey, string networksKey, string noProxyKey);
}
