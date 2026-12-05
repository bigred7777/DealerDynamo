using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Testing;

/// <summary>Opens a <see cref="PlatformDbContext"/> as a given tenant/user against the app connection string.</summary>
public static class TenantScope
{
    public static PlatformDbContext Create(
        SqlServerFixture f, Guid? tenantId, Guid? userId = null, string? connectionString = null)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(connectionString ?? f.AppConnectionString)
            .Options;
        return new PlatformDbContext(options, new FixedTenantContext(tenantId, userId));
    }

    private sealed record FixedTenantContext(Guid? TenantId, Guid? UserId) : ITenantContext;
}
