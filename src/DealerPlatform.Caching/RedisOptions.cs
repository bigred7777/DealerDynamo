using StackExchange.Redis;

namespace DealerPlatform.Caching;

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    /// <summary>Secret: comes from an environment variable or user secrets, never from committed config.</summary>
    public string ConnectionString { get; set; } = "localhost:6379";

    /// <summary>Key prefix segment: keys are <c>dp:{Environment}:...</c>.</summary>
    public string Environment { get; set; } = "dev";

    /// <summary>TTL of a tenant snapshot in Redis. Short on purpose: it bounds staleness (tenant suspension) if an invalidation fails.</summary>
    public TimeSpan SettingsTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>TTL of the per-tenant invalidation version key (refreshed on each bump).</summary>
    public TimeSpan VersionTtl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>TTL of the per-process copy of a snapshot. Also the staleness bound if an invalidation message is lost.</summary>
    public TimeSpan LocalTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Parses the connection string and applies the platform defaults: the host starts even when Redis is down
    /// (<c>AbortOnConnectFail = false</c>) and commands fail immediately while disconnected (no backlog), so callers
    /// reach their fail-open / fail-closed / fall-back paths quickly instead of queueing until the sync timeout.
    /// </summary>
    public ConfigurationOptions ToConfiguration()
    {
        var c = ConfigurationOptions.Parse(ConnectionString);
        c.AbortOnConnectFail = false;
        c.BacklogPolicy = BacklogPolicy.FailFast;
        return c;
    }
}
