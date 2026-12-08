using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using PlatformRedisOptions = DealerPlatform.Caching.RedisOptions;
using SignalRRedisOptions = Microsoft.AspNetCore.SignalR.StackExchangeRedis.RedisOptions;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// SignalR for the API (hosts <see cref="NotificationsHub"/>) and for the Workers process (sends through
/// <c>IHubContext&lt;NotificationsHub&gt;</c> without hosting the endpoint). Both use the Redis backplane on their own connection,
/// built from the <c>Redis</c> section, with channel prefix <c>dp:{environment}:signalr</c>, so the two processes must share the
/// Redis server and <c>Redis:Environment</c>.
/// </summary>
public static class RealtimeSetup
{
    public const string HubsPrefix = "/hubs";

    public const string NotificationsPath = HubsPrefix + "/notifications";

    /// <summary>The backplane's Redis channel prefix for an environment.</summary>
    public static string ChannelPrefix(string environment) => $"dp:{environment}:signalr";

    /// <summary>
    /// <c>AddSignalR().AddStackExchangeRedis(...)</c> with the platform's settings. Needs a singleton
    /// <see cref="PlatformRedisOptions"/> (bound from <c>Redis</c>); the backplane connection fails fast while Redis is down
    /// (sends throw; the host starts regardless).
    /// </summary>
    public static ISignalRServerBuilder AddPlatformSignalR(this IServiceCollection services)
    {
        var builder = services.AddSignalR().AddStackExchangeRedis();
        // Plan 4 Task 15: the backplane's connection is opened through BackplaneConnections, and its lifetime manager tolerates a Redis that
        // does not answer the UNSUBSCRIBE sent at shutdown (TolerantRedisHubLifetimeManager): disposing the host never throws for it.
        services.TryAddSingleton<BackplaneConnections>();
        services.Replace(ServiceDescriptor.Singleton(typeof(HubLifetimeManager<>), typeof(TolerantRedisHubLifetimeManager<>)));
        services.AddOptions<SignalRRedisOptions>().Configure<PlatformRedisOptions, BackplaneConnections>((o, redis, connections) =>
        {
            o.Configuration = redis.ToConfiguration();
            o.Configuration.ChannelPrefix = RedisChannel.Literal(ChannelPrefix(redis.Environment));
            o.ConnectionFactory = log => connections.ConnectAsync(o.Configuration, log);
        });
        return builder;
    }

    /// <summary>The API's realtime services: SignalR with the backplane, hub settings and the connection re-validator.</summary>
    public static IServiceCollection AddPlatformRealtime(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddPlatformSignalR();
        services.AddOptions<RealtimeOptions>().Bind(configuration.GetSection(RealtimeOptions.SectionName))
            .Validate(o => o.RevalidationInterval > TimeSpan.Zero, "Realtime:RevalidationInterval must be positive.");
        services.AddSingleton<ConnectionRevalidator>();
        return services;
    }

    /// <summary>WebSockets and the hub origin check. Before authentication: a foreign origin is refused before any other work.</summary>
    public static WebApplication UsePlatformRealtime(this WebApplication app)
    {
        app.UseWebSockets();
        app.UseMiddleware<HubOriginMiddleware>();
        return app;
    }

    /// <summary>
    /// Maps <see cref="NotificationsHub"/>: WebSockets only, full (MFA-done) session required. <c>CloseOnAuthenticationExpiration</c>:
    /// SignalR closes the connection when the sign-in cookie it was opened with expires (I4); a sliding renewal of the cookie does
    /// not extend a live connection, so the client reconnects with its current cookie.
    /// </summary>
    public static IEndpointRouteBuilder MapPlatformRealtime(this IEndpointRouteBuilder app)
    {
        app.MapHub<NotificationsHub>(NotificationsPath, o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.CloseOnAuthenticationExpiration = true;
        }).RequireAuthorization();
        return app;
    }

    internal static bool IsHubPath(PathString path) => path.StartsWithSegments(HubsPrefix, StringComparison.OrdinalIgnoreCase);
}
