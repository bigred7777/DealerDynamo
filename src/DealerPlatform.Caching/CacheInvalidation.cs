using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

/// <summary>
/// Pub/sub fan-out of "tenant X changed". Register as a singleton; construction subscribes (best effort).
/// Pub/sub is at-most-once: messages are lost while a connection is down. Two bounds keep that safe: when the
/// connection is restored every subscriber discards ALL its local copies (<see cref="Invalidated"/> with null),
/// and the local copy TTL (30 s) caps staleness regardless.
/// </summary>
public sealed class CacheInvalidation : IDisposable
{
    private readonly IConnectionMultiplexer _redis;
    private readonly RedisKeys _keys;
    private readonly ILogger<CacheInvalidation> _logger;
    private readonly object _gate = new();
    private bool _subscribed;

    /// <summary>Raised with a tenant id, or null meaning "drop everything".</summary>
    public event Action<Guid?>? Invalidated;

    public CacheInvalidation(IConnectionMultiplexer redis, RedisKeys keys, ILogger<CacheInvalidation> logger)
    {
        _redis = redis;
        _keys = keys;
        _logger = logger;
        _redis.ConnectionRestored += OnRestored;
        TrySubscribe();
    }

    public async Task PublishAsync(Guid tenantId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _redis.GetSubscriber().PublishAsync(RedisChannel.Literal(_keys.InvalidateChannel), tenantId.ToString("N"));
    }

    private void OnRestored(object? sender, ConnectionFailedEventArgs e)
    {
        TrySubscribe();
        Invalidated?.Invoke(null);
    }

    private void TrySubscribe()
    {
        lock (_gate)
        {
            if (_subscribed) return;
            try
            {
                _redis.GetSubscriber().Subscribe(RedisChannel.Literal(_keys.InvalidateChannel), OnMessage);
                _subscribed = true;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger.LogWarning(ex, "Could not subscribe to {Channel}; local copies expire by TTL until Redis returns", _keys.InvalidateChannel);
            }
        }
    }

    private void OnMessage(RedisChannel channel, RedisValue value)
    {
        if (Guid.TryParseExact((string?)value, "N", out var id))
            Invalidated?.Invoke(id);
    }

    public void Dispose() => _redis.ConnectionRestored -= OnRestored;
}
