namespace DealerPlatform.Caching;

/// <summary>Builds every Redis key and channel name. Tenant data: <c>dp:{env}:t:{tenantId:N}:{suffix}</c>.</summary>
public sealed class RedisKeys(string environment)
{
    public RedisKeys(RedisOptions options) : this(options.Environment) { }

    public string Environment { get; } = string.IsNullOrWhiteSpace(environment) ? "dev" : environment;

    public string Prefix => $"dp:{Environment}:";

    public string Tenant(Guid tenantId, string suffix) => $"{Prefix}t:{tenantId:N}:{suffix}";

    public string Global(string suffix) => $"{Prefix}g:{suffix}";

    /// <summary>Pub/sub channel on which a changed tenant id is announced.</summary>
    public string InvalidateChannel => $"{Prefix}invalidate";

    /// <summary>Locks and rate limits take caller-built keys; they must carry the environment prefix.</summary>
    internal string RequirePrefixed(string key)
    {
        if (!key.StartsWith(Prefix, StringComparison.Ordinal))
            throw new ArgumentException($"Redis keys must be built with RedisKeys (prefix '{Prefix}').", nameof(key));
        return key;
    }
}
