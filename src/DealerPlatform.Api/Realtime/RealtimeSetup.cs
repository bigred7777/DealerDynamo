using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using PlatformRedisOptions = DealerPlatform.Caching.RedisOptions;
using SignalRRedisOptions = Microsoft.AspNetCore.SignalR.StackExchangeRedis.RedisOptions;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// SignalR for the API (hosts <see cref="NotificationsHub"/> for dealership users and <see cref="StaffHub"/> for staff) and for the Workers process (sends through
/// <c>IHubContext&lt;NotificationsHub&gt;</c> without hosting the endpoint). Both use the Redis backplane on their own connection,
/// built from the <c>Redis</c> section, with channel prefix <c>dp:{environment}:signalr</c>, so the two processes must share the
/// Redis server and <c>Redis:Environment</c>.
/// </summary>
public static class RealtimeSetup
{
    public const string HubsPrefix = "/hubs";

    public const string NotificationsPath = HubsPrefix + "/notifications";

    /// <summary>The staff-only hub (chat plan Task 5, C17).</summary>
    public const string StaffPath = HubsPrefix + "/staff";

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
            .Validate(o => o.RevalidationInterval > TimeSpan.Zero, "Realtime:RevalidationInterval must be positive.")
            .Validate(o => o.PermissionReadTimeout > TimeSpan.Zero, "Realtime:PermissionReadTimeout must be positive.");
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
    /// Maps <see cref="NotificationsHub"/> (full, MFA-done session: the default policy) and <see cref="StaffHub"/> (the operator policy:
    /// full session of a staff account), both through <see cref="ConnectionOptions"/>.
    /// </summary>
    public static IEndpointRouteBuilder MapPlatformRealtime(this IEndpointRouteBuilder app)
    {
        app.MapHub<NotificationsHub>(NotificationsPath, ConnectionOptions).RequireAuthorization();
        app.MapStaffHub();
        return app;
    }

    /// <summary>
    /// Maps <see cref="StaffHub"/> at <paramref name="path"/> (production: <see cref="StaffPath"/>, the only path tenant resolution lets staff
    /// through on) with <see cref="ConnectionOptions"/> and the operator policy. One function, so a test host can map the same hub, options
    /// and policy a second time at a path outside <c>/hubs</c> and check the policy on its own.
    /// </summary>
    public static HubEndpointConventionBuilder MapStaffHub(this IEndpointRouteBuilder app, string path = StaffPath) =>
        app.MapHub<StaffHub>(path, ConnectionOptions).RequireAuthorization(Auth.AuthSetup.OperatorPolicy);

    /// <summary>
    /// Every hub's connection settings: WebSockets only. <c>CloseOnAuthenticationExpiration</c>: SignalR closes the connection when the
    /// sign-in cookie it was opened with expires (I4); a sliding renewal of the cookie does not extend a live connection, so the client
    /// reconnects with its current cookie.
    /// </summary>
    public static void ConnectionOptions(HttpConnectionDispatcherOptions o)
    {
        o.Transports = HttpTransportType.WebSockets;
        o.CloseOnAuthenticationExpiration = true;
    }

    /// <summary>
    /// The request matched the connection endpoint (not the negotiate route) of <see cref="NotificationsHub"/> or <see cref="StaffHub"/>
    /// at its production path: the endpoint carries SignalR's hub metadata for one of the two hubs and the path is exactly that hub's.
    /// </summary>
    internal static bool IsHubWebSocketEndpoint(HttpContext context)
    {
        var hub = context.GetEndpoint()?.Metadata.GetMetadata<HubMetadata>()?.HubType;
        var path = context.Request.Path;
        return (hub == typeof(NotificationsHub) && path.Equals(NotificationsPath, StringComparison.OrdinalIgnoreCase))
            || (hub == typeof(StaffHub) && path.Equals(StaffPath, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsHubPath(PathString path) => path.StartsWithSegments(HubsPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Any path in the staff hub's segment (<c>/hubs/staff</c>, <c>/hubs/staff/...</c>, any letter case): where non-staff are refused.</summary>
    internal static bool IsStaffHubPath(PathString path) => path.StartsWithSegments(StaffPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Exactly the staff hub's two routes, its connection and its negotiate endpoint (any letter case): the only hub paths staff are let
    /// through on. Anything else under the segment (a trailing slash, a deeper path) is refused to them.
    /// </summary>
    internal static bool IsStaffHubEndpoint(PathString path) =>
        path.Equals(StaffPath, StringComparison.OrdinalIgnoreCase) || path.Equals(StaffPath + "/negotiate", StringComparison.OrdinalIgnoreCase);
}
