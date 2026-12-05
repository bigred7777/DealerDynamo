using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Migrator;

public static class DatabaseMigrator
{
    public static async Task MigrateAsync(string adminConnectionString, CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(adminConnectionString)
            .Options;
        await using var db = new PlatformDbContext(options, new NullTenantContext());
        await db.Database.MigrateAsync(ct);
    }
}
