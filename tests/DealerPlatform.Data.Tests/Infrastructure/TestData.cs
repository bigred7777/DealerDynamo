using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Infrastructure;

public static class TestData
{
    /// <summary>
    /// Inserts a Tenant (admin connection: dp_app may only read platform.Tenant) and one Rooftop (app connection, so
    /// least privilege and RLS apply). The tenant id is generated client-side and set as the session context first,
    /// so both inserts pass the tenant block predicates.
    /// </summary>
    public static async Task<(Guid TenantId, Guid RooftopId)> SeedTenantAsync(SqlServerFixture f, string name)
    {
        var tenantId = Guid.NewGuid();
        var rooftopId = Guid.NewGuid();
        await using (var admin = TenantScope.Create(f, tenantId, connectionString: f.AdminConnectionString))
        {
            admin.Add(new Tenant { Id = tenantId, Name = name, Status = TenantStatus.Active });
            await admin.SaveChangesAsync();
        }

        await using var db = TenantScope.Create(f, tenantId);
        db.Add(new Rooftop { Id = rooftopId, TenantId = tenantId, Name = name + " Main", DealerCode = "D-" + rooftopId.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, rooftopId);
    }
}
