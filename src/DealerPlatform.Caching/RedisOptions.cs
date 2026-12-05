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
    /// How long a synchronous command may wait for Redis (M2). Short, so a hung (connected but unresponsive) server reaches the
    /// callers' fallbacks within a request instead of after StackExchange.Redis' 5 s default. Overrides <c>syncTimeout</c> in the
    /// connection string.
    /// </summary>
    public TimeSpan SyncTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long an asynchronous command may wait for Redis (M2); overrides <c>asyncTimeout</c> in the connection string.</summary>
    public TimeSpan AsyncTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Parses the connection string and applies the platform defaults: the host starts even when Redis is down
    /// (<c>AbortOnConnectFail = false</c>), commands fail immediately while disconnected (no backlog) and time out after
    /// <see cref="SyncTimeout"/>/<see cref="AsyncTimeout"/>, so callers reach their fail-open / fail-closed / fall-back paths quickly.
    /// </summary>
    public ConfigurationOptions ToConfiguration()
    {
        var c = ConfigurationOptions.Parse(ConnectionString);
        c.AbortOnConnectFail = false;
        c.BacklogPolicy = BacklogPolicy.FailFast;
        c.SyncTimeout = (int)SyncTimeout.TotalMilliseconds;
        c.AsyncTimeout = (int)AsyncTimeout.TotalMilliseconds;
        return c;
    }

    /// <summary>
    /// Startup check outside Development/Test (M1): <c>Redis:ConnectionString</c> must be configured explicitly (the default points
    /// at localhost) and <c>Redis:Environment</c> must be set to something other than the development prefix <c>dev</c>, so
    /// environments that share a Redis server never share keys. The message names the setting, never its value.
    /// </summary>
    /// <exception cref="InvalidOperationException">A setting is missing or still a development default.</exception>
    public static void RequireExplicit(string? connectionString, string? environment)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(ConnectionString)}' is required outside Development (environment variable Redis__ConnectionString or user secrets).");
        if (string.IsNullOrWhiteSpace(environment) || string.Equals(environment.Trim(), "dev", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(Environment)}' must be set outside Development to this environment's key prefix (not the development prefix).");
    }
}
