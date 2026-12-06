using System.Collections.Concurrent;
using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

/// <summary>
/// A tenant's status, enabled modules and settings. <see cref="Settings"/> holds the tenant-wide rows (RooftopId NULL);
/// <see cref="RooftopSettings"/> the rooftop overrides by rooftop (ruling R13), null or missing when there are none (and in entries
/// cached before overrides existed). Read a value with <see cref="Setting"/>: the rooftop row first, then the tenant row. The whole
/// snapshot is cached per tenant, so <see cref="ITenantSettingsCache.InvalidateAsync"/> drops the overrides with it.
/// </summary>
public sealed record TenantSettingsSnapshot(
    TenantStatus Status,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<ModuleKey> Modules,
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>>? RooftopSettings = null)
{
    /// <summary>The rooftop's value for <paramref name="key"/> if it overrides it, else the tenant's, else null.</summary>
    public string? Setting(string key, Guid? rooftopId = null) =>
        rooftopId is { } rooftop && RooftopSettings is { } overrides && overrides.TryGetValue(rooftop, out var own) && own.TryGetValue(key, out var value)
            ? value
            : Settings.TryGetValue(key, out var tenantValue) ? tenantValue : null;
}

public interface ITenantSettingsCache
{
    Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Drops the Redis copy and tells every process to drop its local copy. Throws if Redis is unreachable.</summary>
    Task InvalidateAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>
/// Read-through cache: local copy (30 s) -> Redis (30 s) -> SQL, read as the tenant (RLS applies).
/// If Redis is unreachable, reads fall back to SQL and log a warning. Staleness is bounded by 30 s + 30 s even when an
/// invalidation fails (tenant status gates access: Review Focus 3). Fills are guarded by a per-tenant version so a
/// load that raced an invalidation cannot cache its old data.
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

    // Bumped on every invalidation seen by this process (own or via pub/sub). A load that started before a bump must not fill L1.
    private readonly ConcurrentDictionary<Guid, long> _tenantEpoch = new();
    private long _globalEpoch;

    private const string FillScript =
        "local v = redis.call('GET', KEYS[2]) if not v then v = '' end " +
        "if v == ARGV[1] then redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3]) return 1 end return 0";
    private const string BumpScript =
        "local n = redis.call('INCR', KEYS[1]) redis.call('PEXPIRE', KEYS[1], ARGV[1]) return n";

    /// <summary>Test seam: runs after the SQL read and before anything is cached.</summary>
    internal Func<Guid, Task>? AfterSqlLoad { get; set; }

    private void OnInvalidated(Guid? tenantId)
    {
        if (tenantId is { } id)
        {
            _tenantEpoch.AddOrUpdate(id, 1, (_, v) => v + 1);
            _local.TryRemove(id, out _);
        }
        else
        {
            Interlocked.Increment(ref _globalEpoch);
            _local.Clear();
        }
    }

    private (long Tenant, long Global) Epoch(Guid tenantId) =>
        (_tenantEpoch.TryGetValue(tenantId, out var t) ? t : 0, Interlocked.Read(ref _globalEpoch));

    private string Key(Guid tenantId) => _keys.Tenant(tenantId, "settings");

    private string VersionKey(Guid tenantId) => _keys.Tenant(tenantId, "settings:ver");

    public async Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct)
    {
        if (_local.TryGetValue(tenantId, out var hit) && hit.Expires > _time.GetUtcNow())
            return hit.Snapshot;

        var epoch = Epoch(tenantId);
        TenantSettingsSnapshot? snapshot = null;
        var redisUp = true;
        RedisValue version = RedisValue.EmptyString;
        try
        {
            var db = _redis.GetDatabase();
            // Version first: a fill is only allowed if it is still the current version after the SQL read.
            var ver = await db.StringGetAsync(VersionKey(tenantId));
            version = ver.HasValue ? ver : RedisValue.EmptyString;
            var cached = await db.StringGetAsync(Key(tenantId));
            if (cached.HasValue)
            {
                try
                {
                    snapshot = JsonSerializer.Deserialize<TenantSettingsSnapshot>((string)cached!, Json);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    _logger.LogWarning(ex, "Discarding unreadable cached settings of tenant {TenantId}", tenantId);
                }
                if (snapshot is null)
                    await db.KeyDeleteAsync(Key(tenantId));
            }
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            redisUp = false;
            _logger.LogWarning(ex, "Redis unavailable; reading settings of tenant {TenantId} from SQL", tenantId);
        }

        if (snapshot is null)
        {
            snapshot = await LoadAsync(tenantId, ct);
            if (AfterSqlLoad is { } hook) await hook(tenantId);
            if (redisUp)
            {
                try
                {
                    await _redis.GetDatabase().ScriptEvaluateAsync(FillScript,
                        [(RedisKey)Key(tenantId), (RedisKey)VersionKey(tenantId)],
                        [version, JsonSerializer.Serialize(snapshot, Json), (long)_options.SettingsTtl.TotalMilliseconds]);
                }
                catch (Exception ex) when (ex is RedisException or TimeoutException)
                {
                    _logger.LogWarning(ex, "Could not cache settings of tenant {TenantId} in Redis", tenantId);
                }
            }
        }

        if (Epoch(tenantId) == epoch)
            _local[tenantId] = (snapshot, _time.GetUtcNow() + _options.LocalTtl);
        return snapshot;
    }

    public async Task InvalidateAsync(Guid tenantId, CancellationToken ct)
    {
        OnInvalidated(tenantId);
        var db = _redis.GetDatabase();
        // Bump the version first so an in-flight fill that read the old version cannot write its stale snapshot.
        await db.ScriptEvaluateAsync(BumpScript, [(RedisKey)VersionKey(tenantId)], [(long)_options.VersionTtl.TotalMilliseconds]);
        await db.KeyDeleteAsync(Key(tenantId));
        await _invalidation.PublishAsync(tenantId, ct);
    }

    private async Task<TenantSettingsSnapshot> LoadAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = _dbFactory(tenantId);
        var status = await db.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Tenant {tenantId} not found.");
        var rows = await db.Set<TenantSetting>().Where(s => s.TenantId == tenantId).OrderBy(s => s.Key)
            .Select(s => new { s.RooftopId, s.Key, s.Value }).ToListAsync(ct);
        var settings = rows.Where(r => r.RooftopId is null).ToDictionary(r => r.Key, r => r.Value);
        var rooftopSettings = rows.Where(r => r.RooftopId is not null)
            .GroupBy(r => r.RooftopId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, string>)g.ToDictionary(r => r.Key, r => r.Value));
        var modules = await db.Set<FeatureFlag>().Where(f => f.TenantId == tenantId && f.IsEnabled)
            .Select(f => f.Module).ToListAsync(ct);
        modules.Sort();
        return new TenantSettingsSnapshot(status, settings, modules, rooftopSettings);
    }
}
