using System.Collections.Concurrent;
using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

public sealed record TenantSettingsSnapshot(
    TenantStatus Status,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<ModuleKey> Modules);

public interface ITenantSettingsCache
{
    Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Drops the Redis copy and tells every process to drop its local copy. Throws if Redis is unreachable.</summary>
    Task InvalidateAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>
/// Read-through cache: local copy (30 s) -> Redis (10 min) -> SQL, read as the tenant (RLS applies).
/// If Redis is unreachable, reads fall back to SQL and log a warning.
/// The host registers: singleton IConnectionMultiplexer, RedisOptions, RedisKeys, CacheInvalidation, TimeProvider and
/// a <c>Func&lt;Guid, PlatformDbContext&gt;</c> that creates a NEW context (never pooled) bound to the given tenant;
/// the cache disposes each context it creates.
/// </summary>
public sealed class TenantSettingsCache : ITenantSettingsCache
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private readonly IConnectionMultiplexer _redis;
    private readonly Func<Guid, PlatformDbContext> _dbFactory;
    private readonly RedisKeys _keys;
    private readonly RedisOptions _options;
    private readonly CacheInvalidation _invalidation;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantSettingsCache> _logger;
    private readonly ConcurrentDictionary<Guid, (TenantSettingsSnapshot Snapshot, DateTimeOffset Expires)> _local = new();

    public TenantSettingsCache(
        IConnectionMultiplexer redis, Func<Guid, PlatformDbContext> dbFactory, RedisKeys keys, RedisOptions options,
        CacheInvalidation invalidation, TimeProvider time, ILogger<TenantSettingsCache> logger)
    {
        _redis = redis;
        _dbFactory = dbFactory;
        _keys = keys;
        _options = options;
        _invalidation = invalidation;
        _time = time;
        _logger = logger;
        _invalidation.Invalidated += OnInvalidated;
    }

    private void OnInvalidated(Guid? tenantId)
    {
        if (tenantId is { } id) _local.TryRemove(id, out _);
        else _local.Clear();
    }

    private string Key(Guid tenantId) => _keys.Tenant(tenantId, "settings");

    public async Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_local.TryGetValue(tenantId, out var hit) && hit.Expires > now)
            return hit.Snapshot;

        TenantSettingsSnapshot? snapshot = null;
        var redisUp = true;
        try
        {
            var cached = await _redis.GetDatabase().StringGetAsync(Key(tenantId));
            if (cached.HasValue)
                snapshot = JsonSerializer.Deserialize<TenantSettingsSnapshot>((string)cached!, Json);
        }
        catch (RedisException ex)
        {
            redisUp = false;
            _logger.LogWarning(ex, "Redis unavailable; reading settings of tenant {TenantId} from SQL", tenantId);
        }

        if (snapshot is null)
        {
            snapshot = await LoadAsync(tenantId, ct);
            if (redisUp)
            {
                try
                {
                    await _redis.GetDatabase().StringSetAsync(Key(tenantId), JsonSerializer.Serialize(snapshot, Json), _options.SettingsTtl);
                }
                catch (RedisException ex)
                {
                    _logger.LogWarning(ex, "Could not cache settings of tenant {TenantId} in Redis", tenantId);
                }
            }
        }

        _local[tenantId] = (snapshot, _time.GetUtcNow() + _options.LocalTtl);
        return snapshot;
    }

    public async Task InvalidateAsync(Guid tenantId, CancellationToken ct)
    {
        _local.TryRemove(tenantId, out _);
        await _redis.GetDatabase().KeyDeleteAsync(Key(tenantId));
        await _invalidation.PublishAsync(tenantId, ct);
    }

    private async Task<TenantSettingsSnapshot> LoadAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = _dbFactory(tenantId);
        var status = await db.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Tenant {tenantId} not found.");
        var settings = await db.Set<TenantSetting>().Where(s => s.TenantId == tenantId).OrderBy(s => s.Key)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var modules = await db.Set<FeatureFlag>().Where(f => f.TenantId == tenantId && f.IsEnabled)
            .Select(f => f.Module).ToListAsync(ct);
        modules.Sort();
        return new TenantSettingsSnapshot(status, settings, modules);
    }
}
