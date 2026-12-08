using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// The Redis backplane's lifetime manager, tolerant at shutdown (Plan 4 Task 15, carried requirement 2). <see cref="RedisHubLifetimeManager{THub}"/>
/// unsubscribes synchronously when disposed (UNSUBSCRIBE under the connection's sync timeout, 500 ms in production), so a Redis that does not
/// answer in time (a cold container, a network blip during a deploy) made disposing the host throw a <c>RedisTimeoutException</c>, and skipped the
/// rest of the host's disposal. Pub/sub state dies with the connection anyway, so a failed unsubscribe is logged (Information, the exception type
/// only) and the backplane's connection is still closed (<see cref="BackplaneConnections"/>, which owns it).
/// </summary>
public sealed partial class TolerantRedisHubLifetimeManager<THub> : RedisHubLifetimeManager<THub>, IDisposable where THub : Hub
{
    private readonly ILogger<TolerantRedisHubLifetimeManager<THub>> _logger;
    private readonly BackplaneConnections _connections;
    private int _disposed;

    public TolerantRedisHubLifetimeManager(
        ILogger<RedisHubLifetimeManager<THub>> baseLogger, IOptions<RedisOptions> options, IHubProtocolResolver hubProtocolResolver,
        IOptions<HubOptions> globalHubOptions, IOptions<HubOptions<THub>> hubOptions, ILogger<TolerantRedisHubLifetimeManager<THub>> logger,
        BackplaneConnections connections)
        : base(baseLogger, options, hubProtocolResolver, globalHubOptions, hubOptions)
    {
        _logger = logger;
        _connections = connections;
    }

    /// <summary>Re-implements <see cref="IDisposable"/>: the container calls this, which wraps the base disposal.</summary>
    void IDisposable.Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        try
        {
            base.Dispose();
        }
        catch (Exception e) when (e is RedisException or TimeoutException or ObjectDisposedException)
        {
            LogUnsubscribeFailed(_logger, e.GetType().Name);
        }
        finally
        {
            // The base disposes its connection only after a successful unsubscribe; close it either way.
            _connections.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SignalR backplane: unsubscribing at shutdown failed ({Error}); the Redis connection is closed anyway.")]
    private static partial void LogUnsubscribeFailed(ILogger logger, string error);
}

/// <summary>
/// The Redis connections the SignalR backplane opened (through <see cref="RedisOptions.ConnectionFactory"/>), so they are closed at shutdown even
/// when the backplane's own disposal fails part-way. A singleton; disposing it twice is harmless.
/// </summary>
public sealed class BackplaneConnections : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<IConnectionMultiplexer> _connections = [];

    /// <summary>Connects as the backplane would have, and remembers the connection.</summary>
    public async Task<IConnectionMultiplexer> ConnectAsync(ConfigurationOptions configuration, TextWriter log)
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration, log);
        lock (_gate)
            _connections.Add(connection);
        return connection;
    }

    public void Dispose()
    {
        List<IConnectionMultiplexer> connections;
        lock (_gate)
        {
            connections = [.. _connections];
            _connections.Clear();
        }

        foreach (var connection in connections)
        {
            try
            {
                connection.Dispose();
            }
            catch (Exception e) when (e is RedisException or TimeoutException or ObjectDisposedException)
            {
                // Shutting down: nothing more to do with a connection that cannot close cleanly.
            }
        }
    }
}
