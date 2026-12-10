using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tenancy;

/// <summary>
/// Whether a tenant is open for business (Plan 5 Task 2). A tenant is active while its status is <see cref="TenantStatus.Trial"/> or
/// <see cref="TenantStatus.Active"/>; Suspended and Closed tenants are not. Gates that must not act on a stale status (sending, lead
/// intake, inbound messages) read it with <see cref="StatusAsync"/>, uncached; website serving uses the cached
/// <see cref="ITenantAvailability"/>.
/// </summary>
public static class TenantAvailability
{
    /// <summary>
    /// The status of <paramref name="db"/>'s tenant, read from <c>platform.Tenant</c> now (never cached), on the context's connection and
    /// inside its current transaction when there is one. Throws if the context has no tenant or the tenant row is missing.
    /// </summary>
    public static async Task<TenantStatus> StatusAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The context has no tenant.");
        // Filter by id: RLS shows a dp_platform session every tenant row.
        var statuses = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Status).ToListAsync(ct);
        return statuses.Count == 1 ? statuses[0] : throw new InvalidOperationException("The context's tenant was not found.");
    }

    /// <summary>True for <see cref="TenantStatus.Trial"/> and <see cref="TenantStatus.Active"/>.</summary>
    public static bool IsActive(TenantStatus s) => s is TenantStatus.Trial or TenantStatus.Active;
}

/// <summary>Cached tenant availability, for serving dealer websites (staleness bounded by the settings cache's 30 s + 30 s TTLs).</summary>
public interface ITenantAvailability
{
    /// <summary>
    /// Whether <paramref name="tenantId"/> is active (<see cref="TenantAvailability.IsActive"/>), from the settings cache. False for a tenant
    /// that does not exist (final review C5: an unknown tenant is never online).
    /// </summary>
    Task<bool> IsOnlineAsync(Guid tenantId, CancellationToken ct);
}

/// <summary><see cref="ITenantAvailability"/> over <see cref="ITenantSettingsCache"/> (the status in the tenant's cached snapshot).</summary>
public sealed class TenantAvailabilityService(ITenantSettingsCache cache) : ITenantAvailability
{
    public async Task<bool> IsOnlineAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            return TenantAvailability.IsActive((await cache.GetAsync(tenantId, ct)).Status);
        }
        catch (KeyNotFoundException)
        {
            // The settings cache's answer for a tenant that does not exist.
            return false;
        }
    }
}
