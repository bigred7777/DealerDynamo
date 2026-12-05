using System.Collections.Concurrent;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Caching;

[Collection("platform")]
public class CachingTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private static string Env() => "t" + Guid.NewGuid().ToString("N")[..8];

    private async Task<IConnectionMultiplexer> ConnectAsync() =>
        await ConnectionMultiplexer.ConnectAsync(new RedisOptions
        {
            ConnectionString = platform.Redis.ConnectionString,
            SyncTimeout = RedisFixture.CommandTimeout,
            AsyncTimeout = RedisFixture.CommandTimeout,
        }.ToConfiguration());

    private static async Task<IConnectionMultiplexer> ConnectDownAsync()
    {
        var o = new RedisOptions { ConnectionString = "127.0.0.1:1,connectTimeout=300,syncTimeout=300,asyncTimeout=300" }.ToConfiguration();
        return await ConnectionMultiplexer.ConnectAsync(o);
    }

    private sealed class Rig(IConnectionMultiplexer redis, RedisKeys keys, RedisOptions options, CacheInvalidation invalidation,
        TenantSettingsCache cache, ManualTime time, ListLogger<TenantSettingsCache> log, Func<int> sqlLoads)
    {
        public IConnectionMultiplexer Redis => redis;
        public RedisKeys Keys => keys;
        public RedisOptions Options => options;
        public CacheInvalidation Invalidation => invalidation;
        public TenantSettingsCache Cache => cache;
        public ManualTime Time => time;
        public ListLogger<TenantSettingsCache> Log => log;
        public int SqlLoads => sqlLoads();
    }

    private Rig NewRig(IConnectionMultiplexer redis, string env)
    {
        var options = new RedisOptions { Environment = env };
        var keys = new RedisKeys(options);
        var loads = 0;
        var time = new ManualTime();
        var log = new ListLogger<TenantSettingsCache>();
        var inv = new CacheInvalidation(redis, keys, new ListLogger<CacheInvalidation>());
        var cache = new TenantSettingsCache(redis,
            id => { Interlocked.Increment(ref loads); return TenantScope.Create(platform.Sql, id); },
            keys, options, inv, time, log);
        return new Rig(redis, keys, options, inv, cache, time, log, () => loads);
    }

    private async Task<Guid> SeedAsync(string settingValue = "v1")
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(platform.Sql, "Cache " + Guid.NewGuid().ToString("N")[..6]);
        await using var db = TenantScope.Create(platform.Sql, tenantId);
        db.Add(new TenantSetting { TenantId = tenantId, Key = "timezone", Value = settingValue });
        await db.SaveChangesAsync();

        // dp_app only reads feature flags; operators (admin connection here) write them.
        await using var admin = TenantScope.Create(platform.Sql, tenantId, connectionString: platform.Sql.AdminConnectionString);
        admin.Add(new FeatureFlag { TenantId = tenantId, Module = ModuleKey.Crm, IsEnabled = true });
        admin.Add(new FeatureFlag { TenantId = tenantId, Module = ModuleKey.Dms, IsEnabled = false });
        await admin.SaveChangesAsync();
        return tenantId;
    }

    private async Task SetSettingAsync(Guid tenantId, string value)
    {
        await using var db = TenantScope.Create(platform.Sql, tenantId);
        var s = db.Set<TenantSetting>().Single(x => x.TenantId == tenantId && x.Key == "timezone");
        s.Value = value;
        await db.SaveChangesAsync();
    }

    private static async Task<T> PollAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var v = await read();
            if (done(v) || DateTime.UtcNow > until) return v;
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Settings_read_through_and_cached()
    {
        var tenantId = await SeedAsync();
        var rig = NewRig(await ConnectAsync(), Env());

        var first = await rig.Cache.GetAsync(tenantId, Ct);
        Assert.Equal(TenantStatus.Active, first.Status);
        Assert.Equal("v1", first.Settings["timezone"]);
        Assert.Equal([ModuleKey.Crm], first.Modules);
        Assert.Equal(1, rig.SqlLoads);

        await SetSettingAsync(tenantId, "v2");
        Assert.Equal("v1", (await rig.Cache.GetAsync(tenantId, Ct)).Settings["timezone"]); // local copy
        Assert.Equal(1, rig.SqlLoads);

        rig.Time.Advance(TimeSpan.FromSeconds(31)); // local copy expired, Redis copy still valid
        Assert.Equal("v1", (await rig.Cache.GetAsync(tenantId, Ct)).Settings["timezone"]);
        Assert.Equal(1, rig.SqlLoads);

        await rig.Cache.InvalidateAsync(tenantId, Ct);
        Assert.Equal("v2", (await rig.Cache.GetAsync(tenantId, Ct)).Settings["timezone"]);
        Assert.Equal(2, rig.SqlLoads);
    }

    [Fact]
    public async Task Invalidate_drops_cache_in_other_instance()
    {
        var tenantId = await SeedAsync();
        var env = Env();
        var a = NewRig(await ConnectAsync(), env);
        var b = NewRig(await ConnectAsync(), env);

        Assert.Equal("v1", (await b.Cache.GetAsync(tenantId, Ct)).Settings["timezone"]);
        await SetSettingAsync(tenantId, "v2");
        Assert.Equal("v1", (await b.Cache.GetAsync(tenantId, Ct)).Settings["timezone"]);

        await a.Cache.InvalidateAsync(tenantId, Ct);

        var seen = await PollAsync(async () => (await b.Cache.GetAsync(tenantId, Ct)).Settings["timezone"], v => v == "v2", TimeSpan.FromSeconds(1));
        Assert.Equal("v2", seen);
    }

    [Fact]
    public async Task Lock_is_exclusive_until_released()
    {
        var keys = new RedisKeys(Env());
        var locks = new RedisDistributedLock(await ConnectAsync(), keys, new ListLogger<RedisDistributedLock>());
        var key = keys.Global("lock:exclusive");

        var first = await locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(first);
        Assert.Null(await locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct));

        Assert.True(await first.ExtendAsync(TimeSpan.FromSeconds(60)));
        await first.ReleaseAsync();
        await first.ReleaseAsync(); // idempotent

        await using var second = await locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task Lock_release_by_non_owner_has_no_effect()
    {
        var redis = await ConnectAsync();
        var keys = new RedisKeys(Env());
        var locks = new RedisDistributedLock(redis, keys, new ListLogger<RedisDistributedLock>());
        var key = keys.Global("lock:owner");

        var stale = await locks.TryAcquireAsync(key, TimeSpan.FromMilliseconds(150), Ct);
        Assert.NotNull(stale);
        await PollAsync(async () => await redis.GetDatabase().KeyExistsAsync(key), exists => !exists, TimeSpan.FromSeconds(5));

        var current = await locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(current);

        await stale.ReleaseAsync(); // the previous owner must not free the new owner's lock
        Assert.False(await stale.ExtendAsync(TimeSpan.FromSeconds(60)));
        Assert.True(await redis.GetDatabase().KeyExistsAsync(key));
        Assert.Null(await locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct));
        await current.ReleaseAsync();
    }

    [Fact]
    public async Task Lock_expires_after_ttl()
    {
        var keys = new RedisKeys(Env());
        var locks = new RedisDistributedLock(await ConnectAsync(), keys, new ListLogger<RedisDistributedLock>());
        var key = keys.Global("lock:ttl");

        Assert.NotNull(await locks.TryAcquireAsync(key, TimeSpan.FromMilliseconds(200), Ct));
        var reacquired = await PollAsync(() => locks.TryAcquireAsync(key, TimeSpan.FromSeconds(30), Ct), h => h is not null, TimeSpan.FromSeconds(5));
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task Rate_limiter_blocks_after_limit_and_resets()
    {
        var keys = new RedisKeys(Env());
        var limiter = new RedisRateLimiter(await ConnectAsync(), keys, new ListLogger<RedisRateLimiter>());
        var key = keys.Global("rl:form");
        var window = TimeSpan.FromMilliseconds(500);

        var r1 = await limiter.HitAsync(key, 2, window, Ct);
        var r2 = await limiter.HitAsync(key, 2, window, Ct);
        var r3 = await limiter.HitAsync(key, 2, window, Ct);
        Assert.True(r1.Allowed);
        Assert.Equal(1, r1.Remaining);
        Assert.True(r2.Allowed);
        Assert.Equal(0, r2.Remaining);
        Assert.False(r3.Allowed);
        Assert.InRange(r3.RetryAfter, TimeSpan.FromMilliseconds(1), window);

        var after = await PollAsync(() => limiter.HitAsync(key, 2, window, Ct), r => r.Allowed, TimeSpan.FromSeconds(5));
        Assert.True(after.Allowed);
        Assert.Equal(1, after.Remaining);
    }

    [Fact]
    public async Task Redis_down_settings_fall_back_to_sql()
    {
        var tenantId = await SeedAsync();
        var rig = NewRig(await ConnectDownAsync(), Env());

        var snapshot = await rig.Cache.GetAsync(tenantId, Ct);

        Assert.Equal("v1", snapshot.Settings["timezone"]);
        Assert.Equal(1, rig.SqlLoads);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Redis_down_lock_throws_LockUnavailableException()
    {
        var keys = new RedisKeys(Env());
        var locks = new RedisDistributedLock(await ConnectDownAsync(), keys, new ListLogger<RedisDistributedLock>());
        await Assert.ThrowsAsync<LockUnavailableException>(() => locks.TryAcquireAsync(keys.Global("lock:x"), TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task Redis_down_rate_limiter_allows()
    {
        var keys = new RedisKeys(Env());
        var log = new ListLogger<RedisRateLimiter>();
        var limiter = new RedisRateLimiter(await ConnectDownAsync(), keys, log);

        var r = await limiter.HitAsync(keys.Global("rl:x:ip:203.0.113.9"), 1, TimeSpan.FromSeconds(5), Ct);
        var peek = await limiter.PeekAsync(keys.Global("rl:y:ip:2001:db8::7"), 1, Ct);

        Assert.True(r.Allowed);
        Assert.True(peek.Allowed);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("g:rl:x:ip", StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("g:rl:y:ip", StringComparison.Ordinal));
        // The bucket is named, never its key: the key carries the client IP (no PII in logs).
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("203.0.113.9", StringComparison.Ordinal) || e.Message.Contains("2001:db8", StringComparison.Ordinal));
    }

    [Fact]
    public void Redis_commands_time_out_after_500_ms_by_default_and_the_timeouts_are_configurable()
    {
        // M2: a hung Redis must reach the fallbacks quickly; StackExchange.Redis' own default is 5 s.
        var defaults = new RedisOptions { ConnectionString = "localhost:6379" }.ToConfiguration();
        Assert.Equal(500, defaults.SyncTimeout);
        Assert.Equal(500, defaults.AsyncTimeout);

        var bound = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Redis:ConnectionString"] = "localhost:6379",
            ["Redis:SyncTimeout"] = "00:00:00.250",
            ["Redis:AsyncTimeout"] = "00:00:02",
        }).Build().GetSection(RedisOptions.SectionName).Get<RedisOptions>()!.ToConfiguration();
        Assert.Equal(250, bound.SyncTimeout);
        Assert.Equal(2000, bound.AsyncTimeout);
    }

    [Fact]
    public async Task Rate_limiter_peek_reads_the_count_without_counting()
    {
        var keys = new RedisKeys(Env());
        var limiter = new RedisRateLimiter(await ConnectAsync(), keys, new ListLogger<RedisRateLimiter>());
        var key = keys.Global("rl:failures");

        var empty = await limiter.PeekAsync(key, 2, Ct);
        Assert.True(empty.Allowed);
        Assert.Equal(2, empty.Remaining);
        Assert.True((await limiter.PeekAsync(key, 2, Ct)).Allowed); // peeking counts nothing

        await limiter.HitAsync(key, 2, TimeSpan.FromMinutes(1), Ct);
        var one = await limiter.PeekAsync(key, 2, Ct);
        Assert.True(one.Allowed);
        Assert.Equal(1, one.Remaining);

        await limiter.HitAsync(key, 2, TimeSpan.FromMinutes(1), Ct);
        var full = await limiter.PeekAsync(key, 2, Ct);
        Assert.False(full.Allowed);
        Assert.InRange(full.RetryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Keys_are_tenant_prefixed_and_have_ttl()
    {
        var tenantId = await SeedAsync();
        var env = Env();
        var redis = await ConnectAsync();
        var rig = NewRig(redis, env);
        var locks = new RedisDistributedLock(redis, rig.Keys, new ListLogger<RedisDistributedLock>());
        var limiter = new RedisRateLimiter(redis, rig.Keys, new ListLogger<RedisRateLimiter>());

        await rig.Cache.GetAsync(tenantId, Ct);
        await using var handle = await locks.TryAcquireAsync(rig.Keys.Tenant(tenantId, "lock:job"), TimeSpan.FromMinutes(1), Ct);
        await limiter.HitAsync(rig.Keys.Global("rl:form"), 5, TimeSpan.FromMinutes(1), Ct);

        Assert.Equal($"dp:{env}:t:{tenantId:N}:settings", rig.Keys.Tenant(tenantId, "settings"));
        Assert.Equal($"dp:{env}:g:rl:form", rig.Keys.Global("rl:form"));
        Assert.Equal($"dp:{env}:invalidate", rig.Keys.InvalidateChannel);

        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var found = server.Keys(pattern: $"dp:{env}:*").Select(k => (string)k!).ToList();
        Assert.Equal(3, found.Count);
        Assert.Contains(found, k => k == $"dp:{env}:t:{tenantId:N}:settings");
        foreach (var key in found)
        {
            var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(key);
            Assert.NotNull(ttl);
            Assert.InRange(ttl.Value, TimeSpan.Zero, TimeSpan.FromMinutes(10));
        }
        Assert.InRange((await redis.GetDatabase().KeyTimeToLiveAsync($"dp:{env}:t:{tenantId:N}:settings"))!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.Throws<ArgumentException>(() => locks.TryAcquireAsync("unprefixed", TimeSpan.FromSeconds(1), Ct).GetAwaiter().GetResult());
    }

    private async Task SetStatusAsync(Guid tenantId, TenantStatus status)
    {
        await using var db = TenantScope.Create(platform.Sql, tenantId, connectionString: platform.Sql.AdminConnectionString);
        db.Set<Tenant>().Single(t => t.Id == tenantId).Status = status;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Invalidation_during_a_load_is_not_overwritten_by_the_stale_fill()
    {
        var tenantId = await SeedAsync();
        var redis = await ConnectAsync();
        var rig = NewRig(redis, Env());
        var loaded = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        rig.Cache.AfterSqlLoad = async _ => { loaded.SetResult(); await gate.Task; };

        var reader = rig.Cache.GetAsync(tenantId, Ct); // reads Active, then pauses before caching
        await loaded.Task;
        await SetStatusAsync(tenantId, TenantStatus.Suspended);
        await rig.Cache.InvalidateAsync(tenantId, Ct);
        rig.Cache.AfterSqlLoad = null;
        gate.SetResult();
        await reader;

        Assert.False(await redis.GetDatabase().KeyExistsAsync(rig.Keys.Tenant(tenantId, "settings")));
        Assert.Equal(TenantStatus.Suspended, (await rig.Cache.GetAsync(tenantId, Ct)).Status);
    }

    [Fact]
    public async Task Status_change_is_visible_after_invalidation_here_and_within_L1_window_elsewhere()
    {
        var tenantId = await SeedAsync();
        var env = Env();
        var a = NewRig(await ConnectAsync(), env);
        var b = NewRig(await ConnectAsync(), env);
        Assert.Equal(TenantStatus.Active, (await a.Cache.GetAsync(tenantId, Ct)).Status);
        Assert.Equal(TenantStatus.Active, (await b.Cache.GetAsync(tenantId, Ct)).Status);

        await SetStatusAsync(tenantId, TenantStatus.Suspended);
        await a.Cache.InvalidateAsync(tenantId, Ct);

        Assert.Equal(TenantStatus.Suspended, (await a.Cache.GetAsync(tenantId, Ct)).Status);
        var seen = await PollAsync(async () => (await b.Cache.GetAsync(tenantId, Ct)).Status, v => v == TenantStatus.Suspended, TimeSpan.FromSeconds(1));
        Assert.Equal(TenantStatus.Suspended, seen);
    }

    [Theory]
    [InlineData("not json {")]
    [InlineData("{\"Status\":\"Exploded\",\"Settings\":{},\"Modules\":[]}")]
    public async Task Corrupt_cached_payload_is_a_miss(string payload)
    {
        var tenantId = await SeedAsync();
        var redis = await ConnectAsync();
        var rig = NewRig(redis, Env());
        var key = rig.Keys.Tenant(tenantId, "settings");
        await redis.GetDatabase().StringSetAsync(key, payload, TimeSpan.FromSeconds(30));

        var snapshot = await rig.Cache.GetAsync(tenantId, Ct);

        Assert.Equal("v1", snapshot.Settings["timezone"]);
        Assert.Equal(1, rig.SqlLoads);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.NotEqual(payload, (string?)await redis.GetDatabase().StringGetAsync(key)); // replaced by a good value
    }
}
