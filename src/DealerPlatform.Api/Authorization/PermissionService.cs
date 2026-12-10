using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace DealerPlatform.Api.Authorization;

/// <summary>A user's permission codes per rooftop (rooftop id → codes), from their roles at each rooftop.</summary>
public sealed class UserPermissions(IReadOnlyDictionary<Guid, IReadOnlySet<string>> byRooftop)
{
    public static readonly UserPermissions None = new(new Dictionary<Guid, IReadOnlySet<string>>());

    public IReadOnlyDictionary<Guid, IReadOnlySet<string>> ByRooftop { get; } = byRooftop;

    public bool Has(string permission, Guid rooftopId) => ByRooftop.TryGetValue(rooftopId, out var codes) && codes.Contains(permission);

    public bool HasAnywhere(string permission) => ByRooftop.Values.Any(codes => codes.Contains(permission));

    public IReadOnlySet<Guid> RooftopsWith(string permission) =>
        ByRooftop.Where(entry => entry.Value.Contains(permission)).Select(entry => entry.Key).ToHashSet();
}

/// <summary>The signed-in user's permissions, read as their tenant (RLS) and cached in Redis for 60 seconds.</summary>
public interface IPermissionService
{
    Task<UserPermissions> GetAsync(Guid userId, CancellationToken ct);

    /// <summary>Evicts the cached permissions of a user of the request's tenant. Throws if Redis is unreachable.</summary>
    Task InvalidateAsync(Guid userId);
}

/// <summary>
/// The tenant-and-user keyed cache behind <see cref="IPermissionService"/> (also used by <see cref="PermissionInvalidationInterceptor"/>,
/// which knows the tenant from the changed rows). Key <c>t:{tenant}:perm:{user}</c>, TTL 60 s. Redis down: every read goes to SQL.
/// </summary>
public sealed partial class PermissionCache(IConnectionMultiplexer redis, RedisKeys keys, Func<Guid, PlatformDbContext> contexts, ILogger<PermissionCache> logger)
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private string Key(Guid tenantId, Guid userId) => keys.Tenant(tenantId, $"perm:{userId:N}");

    public async Task<UserPermissions> GetAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var key = Key(tenantId, userId);
        try
        {
            var cached = await redis.GetDatabase().StringGetAsync(key);
            if (cached.HasValue && TryDecode(cached!, out var hit))
                return hit;
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, e, tenantId);
        }

        var permissions = await LoadAsync(tenantId, userId, ct);
        try
        {
            await redis.GetDatabase().StringSetAsync(key, Encode(permissions), CacheLifetime);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, e, tenantId);
        }
        return permissions;
    }

    /// <summary>Throws if Redis is unreachable (the caller decides what a failed eviction means).</summary>
    public Task InvalidateAsync(Guid tenantId, Guid userId) => redis.GetDatabase().KeyDeleteAsync(Key(tenantId, userId));

    private async Task<UserPermissions> LoadAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        await using var db = contexts(tenantId);
        var rows = await (
                from assignment in db.Set<UserRooftopRole>().AsNoTracking()
                join grant in db.Set<RolePermission>() on assignment.RoleId equals grant.RoleId
                join permission in db.Set<Permission>() on grant.PermissionId equals permission.Id
                where assignment.UserId == userId
                select new { assignment.RooftopId, permission.Code })
            .Distinct()
            .ToListAsync(ct);
        return new UserPermissions(rows.GroupBy(r => r.RooftopId)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<string>)g.Select(r => r.Code).ToHashSet(StringComparer.Ordinal)));
    }

    private static string Encode(UserPermissions permissions) =>
        JsonSerializer.Serialize(permissions.ByRooftop.ToDictionary(e => e.Key, e => e.Value.Order(StringComparer.Ordinal).ToArray()));

    private static bool TryDecode(string json, out UserPermissions permissions)
    {
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<Guid, string[]>>(json);
            permissions = new UserPermissions((map ?? []).ToDictionary(e => e.Key, e => (IReadOnlySet<string>)e.Value.ToHashSet(StringComparer.Ordinal)));
            return map is not null;
        }
        catch (JsonException)
        {
            permissions = UserPermissions.None;
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable; reading permissions of tenant {TenantId} from SQL")]
    private static partial void LogRedisDown(ILogger logger, Exception exception, Guid tenantId);
}

/// <summary>
/// Scoped: the request's tenant and user, and the permissions memoised for the rest of the request (so the endpoint filter and the
/// <see cref="IRooftopScope"/> read the same snapshot). No tenant → no permissions (never throws, never grants).
/// </summary>
public sealed class PermissionService(RequestTenantContext request, PermissionCache cache, Func<Guid, PlatformDbContext> contexts) : IPermissionService
{
    /// <summary>
    /// What an impersonating operator holds, at every rooftop of the tenant: the plain read permissions (codes ending ".read"),
    /// never a sensitive read ("*.sensitive.read"), never a write. Bare impersonation is read-only support access; the middleware also
    /// refuses every method but GET/HEAD (with a session, see <see cref="ImpersonationWritePermissions"/>).
    /// </summary>
    public static readonly IReadOnlySet<string> ImpersonationPermissions = DealerPlatform.Data.Seed.ReferenceData.Permissions
        .Select(p => p.Code)
        .Where(code => code.EndsWith(".read", StringComparison.Ordinal) && !code.Contains(".sensitive.", StringComparison.Ordinal))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// What an impersonation session adds (Plan 5 Task 6), exactly these two: the dealer's configuration and tenant administration. Never a
    /// sensitive or secret-reading permission. Writes still reach only endpoints marked <see cref="Auth.ImpersonatedWriteMetadata"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> ImpersonationWritePermissions = new HashSet<string>(StringComparer.Ordinal) { "crm.configure", "tenant.admin" };

    /// <summary><see cref="ImpersonationPermissions"/> plus <see cref="ImpersonationWritePermissions"/>: what a request under a session holds.</summary>
    internal static readonly IReadOnlySet<string> ImpersonationSessionPermissions =
        ImpersonationPermissions.Union(ImpersonationWritePermissions).ToHashSet(StringComparer.Ordinal);

    private (Guid UserId, UserPermissions Permissions)? _loaded;

    /// <summary>
    /// The permissions of an impersonated request at each of the tenant's rooftops, memoised like a user's: with an impersonation session
    /// (<see cref="RequestTenantContext.ImpersonationSessionId"/>) <see cref="ImpersonationSessionPermissions"/>, without one
    /// <see cref="ImpersonationPermissions"/> only. <see cref="UserPermissions.None"/> when the request is not impersonating.
    /// </summary>
    public async Task<UserPermissions> GetForImpersonationAsync(CancellationToken ct)
    {
        if (!request.IsImpersonating || request.TenantId is not { } tenantId)
            return UserPermissions.None;
        if (_loaded is { } memo && memo.UserId == Guid.Empty)
            return memo.Permissions;
        List<Guid> rooftops;
        await using (var db = contexts(tenantId))
            rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        var set = request.ImpersonationSessionId is null ? ImpersonationPermissions : ImpersonationSessionPermissions;
        var permissions = new UserPermissions(rooftops.ToDictionary(id => id, _ => set));
        _loaded = (Guid.Empty, permissions);
        return permissions;
    }

    /// <summary>The permissions already loaded in this request, or null.</summary>
    internal UserPermissions? Loaded => _loaded?.Permissions;

    public async Task<UserPermissions> GetAsync(Guid userId, CancellationToken ct)
    {
        if (request.TenantId is not { } tenantId)
            return UserPermissions.None;
        if (_loaded is { } memo && memo.UserId == userId)
            return memo.Permissions;
        var permissions = await cache.GetAsync(tenantId, userId, ct);
        _loaded = (userId, permissions);
        return permissions;
    }

    public Task InvalidateAsync(Guid userId)
    {
        _loaded = null;
        return request.TenantId is { } tenantId ? cache.InvalidateAsync(tenantId, userId) : Task.CompletedTask;
    }
}
