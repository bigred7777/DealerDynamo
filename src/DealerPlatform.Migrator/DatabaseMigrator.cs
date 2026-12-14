using DealerPlatform.Data;
using DealerPlatform.Data.Sql;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Migrator;

public static class DatabaseMigrator
{
    /// <summary>
    /// Applies pending migrations (<see cref="PlatformDbContext"/>'s, then <see cref="AccountsDbContext"/>'s, which use the
    /// <c>security</c> manifests the platform migrations create), re-applies every repeatable script (procedures and triggers, <c>CREATE OR ALTER</c>, in
    /// <see cref="SqlScripts.RepeatableNames"/> order) so the database runs the HEAD definitions whatever migration created them,
    /// then re-converges RLS policies and dp_app grants. Every step is idempotent, so this is safe on every deploy and repairs
    /// drift (an altered procedure, a disabled policy, a stray grant). Production deploys are roll-forward only (Sql/README.md).
    /// <para>
    /// Grants: dp_app's come only from the <c>security</c> manifests (<c>usp_ApplyGrants</c>, last). The other runtime roles' EXECUTE
    /// grants sit beside their procedures in the repeatables, so re-applying them here restores a revoked one: dp_platform (operator
    /// procedures), dp_identity (<c>usp_AcceptInviteLink</c>, <c>usp_AcceptInviteLinkV2</c>) and dp_scheduler (<c>usp_ClaimDueJobs</c>, <c>usp_CompleteJob</c>,
    /// <c>usp_FailJob</c>, <c>usp_ReleaseJob</c>, Repeatable/121). <c>usp_ApplyGrants</c> then refuses (and so fails the deploy) if
    /// dp_scheduler holds anything beyond those four (50073), or any runtime role is in another role (50027) or owns a schema (50028).
    /// </para>
    /// </summary>
    public static async Task MigrateAsync(string adminConnectionString, CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(adminConnectionString)
            .Options;
        await using (var db = new PlatformDbContext(options, new NullTenantContext()))
            await db.Database.MigrateAsync(ct);

        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseSqlServer(adminConnectionString)
            .Options;
        await using (var accounts = new AccountsDbContext(accountsOptions))
            await accounts.Database.MigrateAsync(ct);

        // Plain ADO.NET: the scripts are executed verbatim (no EF format-string handling of braces).
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        foreach (var batch in SqlScripts.RepeatableBatches())
            await ExecAsync(conn, batch, ct);
        await ExecAsync(conn, "EXEC security.usp_RebuildTenantPolicies;", ct);
        await ExecAsync(conn, "EXEC security.usp_ApplyGrants;", ct);
    }

    private static async Task ExecAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
