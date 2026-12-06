using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>
/// Serialises consent changes of one contact point for the rest of the caller's transaction (an exclusive application lock owned by
/// the transaction). Every consent writer takes it before reading the point's latest row, so a STOP and a concurrent re-opt-in see each
/// other. The resource name carries the tenant, the channel and a SHA-256 of the point, never the point itself. Needs an open
/// transaction.
/// </summary>
public static class ContactPointLock
{
    public static async Task AcquireAsync(PlatformDbContext db, ContactChannel channel, string point, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(point);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A consent change needs a tenant context.");
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Locking a contact point needs a transaction.");
        var resource = $"dp:consent:{tenantId:N}:{channel}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(point)))}";
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
            IF @r < 0 THROW 50120, 'Could not lock the contact point for a consent change.', 1;
            """, ct);
    }
}
