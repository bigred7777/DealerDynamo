using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Migrator;

public static class DatabaseMigrator
{
    /// <summary>
    /// Applies pending migrations, then re-converges RLS policies and dp_app grants. Both procedures are
    /// idempotent, so this is safe on every deploy and repairs drift (a disabled policy, a stray grant).
    /// </summary>
    public static async Task MigrateAsync(string adminConnectionString, CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(adminConnectionString)
            .Options;
        await using var db = new PlatformDbContext(options, new NullTenantContext());
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("EXEC security.usp_RebuildTenantPolicies;", ct);
        await db.Database.ExecuteSqlRawAsync("EXEC security.usp_ApplyGrants;", ct);
    }
}
