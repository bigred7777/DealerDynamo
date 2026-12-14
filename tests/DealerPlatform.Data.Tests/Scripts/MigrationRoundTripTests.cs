using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Migrator;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// Production deploys are roll-forward only (Sql/README.md), but every Down must still run: on a fresh, unseeded database
/// (a separate one on the same server, so the shared test database is untouched) migrate down to 0, then back up to head,
/// and the result must equal a fresh build. Two chains: AccountsDbContext's migrations depend on PlatformDbContext's (security
/// manifests, role dp_identity), so down is Accounts then Platform, and up (DatabaseMigrator) is Platform then Accounts.
/// </summary>
[Collection("sql")]
public class MigrationRoundTripTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Fresh_database_migrates_down_to_zero_and_back_up_to_an_identical_schema()
    {
        var name = "DealerPlatform_RoundTrip_" + Guid.NewGuid().ToString("N")[..8];
        var master = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var target = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = name }.ConnectionString;
        await Db.ExecAsync(master, $"CREATE DATABASE [{name}]");
        try
        {
            await DatabaseMigrator.MigrateAsync(target);

            await using (var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(target).Options))
            {
                var all = accounts.Database.GetMigrations().ToList();
                Assert.NotEmpty(all);
                Assert.Equal(all, await accounts.Database.GetAppliedMigrationsAsync());

                // Account recovery Task 1: one step down removes identity.usp_ResetTwoFactor and its security.ProcAccess row, and grants
                // are re-applied (usp_ApplyGrants would refuse a ProcAccess row for a procedure that does not exist).
                Assert.Equal(1, (int)(await Db.ScalarAsync(target,
                    "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_ResetTwoFactor'"))!);
                Assert.NotNull(await Db.ScalarAsync(target, "SELECT OBJECT_ID(N'[identity].usp_ResetTwoFactor', N'P')"));
                await accounts.GetService<IMigrator>().MigrateAsync("20261205162145_AccountStore");
                Assert.Equal(0, (int)(await Db.ScalarAsync(target,
                    "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_ResetTwoFactor'"))!);
                Assert.Null(await Db.ScalarAsync(target, "SELECT OBJECT_ID(N'[identity].usp_ResetTwoFactor', N'P')"));
                Assert.Equal(1, (int)(await Db.ScalarAsync(target,
                    "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_CreateInvite'"))!);

                await accounts.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
                Assert.Empty(await accounts.Database.GetAppliedMigrationsAsync());
            }

            await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(target).Options, new NullTenantContext()))
            {
                var all = db.Database.GetMigrations().ToList();
                Assert.Equal(all, await db.Database.GetAppliedMigrationsAsync());

                await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
                Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
            }

            // Nothing is left behind: no objects but the two history tables, no types, policies, security schema or platform roles.
            // (EF's EnsureSchema has no Down counterpart, so the empty domain schemas stay; Up re-ensures them idempotently.)
            var leftovers = await Db.QueryAsync(target, """
                SELECT N'object ' + o.type_desc COLLATE DATABASE_DEFAULT + N' ' + SCHEMA_NAME(o.schema_id) + N'.' + o.name FROM sys.objects o
                WHERE o.is_ms_shipped = 0 AND o.type NOT IN ('IT', 'S')
                  AND NOT (o.schema_id = SCHEMA_ID(N'dbo') AND (o.name = N'__EFMigrationsHistory'
                           OR o.parent_object_id = OBJECT_ID(N'dbo.__EFMigrationsHistory')))
                  AND NOT (o.schema_id = SCHEMA_ID(N'identity') AND (o.name = N'__AccountsMigrationsHistory'
                           OR o.parent_object_id = OBJECT_ID(N'[identity].__AccountsMigrationsHistory')))
                UNION ALL SELECT N'type ' + name FROM sys.types WHERE is_user_defined = 1
                UNION ALL SELECT N'policy ' + name FROM sys.security_policies
                UNION ALL SELECT N'schema ' + name FROM sys.schemas WHERE name = N'security'
                UNION ALL SELECT N'role ' + name FROM sys.database_principals WHERE name LIKE N'dp[_]%';
                """);
            Assert.True(leftovers.Count == 0, "Left after migrating down to 0:\n" + string.Join("\n", leftovers.Select(r => r[0])));

            await DatabaseMigrator.MigrateAsync(target);
            var expected = await SchemaSnapshot.TakeAsync(sql.AdminConnectionString);
            Assert.Contains("accounting.JournalEntry|", expected);
            Assert.Contains("TenantPolicy_crm", expected);
            Assert.Contains("identity.Account|", expected);
            Assert.Contains("dp_identity|3|G|SELECT|identity", expected);
            Assert.Equal(expected, await SchemaSnapshot.TakeAsync(target));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Db.ExecAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }
}
