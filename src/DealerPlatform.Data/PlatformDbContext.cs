using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data;

public class PlatformDbContext(DbContextOptions<PlatformDbContext> options, ITenantContext tenant)
    : DbContext(options)
{
    public ITenantContext Tenant { get; } = tenant;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PlatformDbContext).Assembly);
    }
}
