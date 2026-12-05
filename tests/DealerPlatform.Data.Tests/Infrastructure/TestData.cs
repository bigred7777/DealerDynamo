using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Infrastructure;

public static class TestData
{
    /// <summary>
    /// Inserts a Tenant and one Rooftop with the admin connection. The tenant id is generated client-side and set as the
    /// session context first, so the insert also works once RLS covers platform.Tenant.
    /// </summary>
    public static async Task<(Guid TenantId, Guid RooftopId)> SeedTenantAsync(SqlServerFixture f, string name)
    {
        var tenantId = Guid.NewGuid();
        var rooftopId = Guid.NewGuid();
        await using var db = TenantScope.Create(f, tenantId, connectionString: f.AdminConnectionString);
        db.Add(new Tenant { Id = tenantId, Name = name, Status = TenantStatus.Active });
        await db.SaveChangesAsync();
        db.Add(new Rooftop { Id = rooftopId, TenantId = tenantId, Name = name + " Main", DealerCode = "D-" + rooftopId.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, rooftopId);
    }
}
