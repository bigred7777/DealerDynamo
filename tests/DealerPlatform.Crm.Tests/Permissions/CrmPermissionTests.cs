using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Data.Sql;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Permissions;

[Collection("platform")]
public sealed class CrmPermissionTests(PlatformFixture platform)
{
    private static readonly string[] NewCodes = ["crm.configure", "campaign.manage"];
    private static readonly string[] Receiving = ["SalesManager", "GeneralManager", "GroupAdmin"];

    private SqlServerFixture Sql => platform.Sql;

    [Fact]
    public async Task New_permissions_seeded_and_backfilled_to_existing_roles()
    {
        // Appended right after tenant.admin (existing ids never move; later plans append after them), with the descriptions from the
        // global constraints.
        var codes = ReferenceData.Permissions.Select(p => p.Code).ToList();
        Assert.Equal(NewCodes, codes.Skip(31).Take(2));
        Assert.Equal("customer.read", codes[0]);
        Assert.Equal("tenant.admin", codes[30]);

        await using (var global = TenantScope.Create(Sql, null))
        {
            var seeded = await global.Set<Permission>().Where(p => NewCodes.Contains(p.Code)).ToDictionaryAsync(p => p.Code, p => p.Description);
            Assert.Equal("Configure lead sources, routing rules, sales processes and message templates", seeded["crm.configure"]);
            Assert.Equal("Create and send marketing campaigns", seeded["campaign.manage"]);

            // Templates: SalesManager, GeneralManager and GroupAdmin get both; no other template does.
            var holders = await (
                    from link in global.Set<RoleTemplatePermission>()
                    join template in global.Set<RoleTemplate>() on link.RoleTemplateId equals template.Id
                    join permission in global.Set<Permission>() on link.PermissionId equals permission.Id
                    where NewCodes.Contains(permission.Code)
                    select new { template.Code, Permission = permission.Code })
                .ToListAsync();
            foreach (var code in NewCodes)
                Assert.Equal(Receiving.Order(), holders.Where(h => h.Permission == code).Select(h => h.Code).Order());
        }

        // A tenant onboarded BEFORE the migration: its template roles were copied without the new permissions (simulated by
        // provisioning, then removing them), plus a custom role and a template role whose permissions the tenant trimmed.
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "Backfill " + Guid.NewGuid().ToString("N")[..10]);
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
        {
            await Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;");
            await Db.ExecAsync(conn, """
                DELETE rp FROM platform.RolePermission rp JOIN platform.Permission p ON p.Id = rp.PermissionId
                WHERE p.Code IN (N'crm.configure', N'campaign.manage');
                DELETE rp FROM platform.RolePermission rp JOIN platform.Role r ON r.Id = rp.RoleId JOIN platform.Permission p ON p.Id = rp.PermissionId
                WHERE r.TemplateCode = N'SalesManager' AND p.Code = N'report.read';
                INSERT platform.Role (Id, TenantId, Name, TemplateCode, CreatedAt, UpdatedAt)
                VALUES (NEWID(), @t, N'Custom desk', NULL, SYSUTCDATETIME(), SYSUTCDATETIME());
                """, ("@t", tenantId));
        }

        Assert.Empty(await NewPermissionHoldersAsync(tenantId));

        // The migration's backfill, run as the migrator runs it (admin login, no tenant in SESSION_CONTEXT). Twice: idempotent.
        // R15: the caller's XACT_ABORT setting survives the script, OFF (the first run) as well as ON (the second).
        foreach (var xactAbort in new[] { false, true })
            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString))
            {
                await Db.ExecAsync(admin, xactAbort ? "SET XACT_ABORT ON;" : "SET XACT_ABORT OFF;");
                foreach (var batch in SqlScripts.GetBatches("008_crm_permissions_backfill"))
                    await Db.ExecAsync(admin, batch);
                // The migrator's connection is left without a tenant, and the transient tenant-list user is gone.
                Assert.Null(await Db.ScalarAsync(admin, "SELECT SESSION_CONTEXT(N'TenantId')"));
                Assert.Null(await Db.ScalarAsync(admin, "SELECT DATABASE_PRINCIPAL_ID(N'dp_migration_tenant_list')"));
                Assert.Equal(0, await Db.ScalarAsync(admin, "SELECT @@TRANCOUNT"));
                Assert.Equal(xactAbort, (int)(await Db.ScalarAsync(admin, "SELECT @@OPTIONS & 16384"))! != 0);
            }

        var after = await NewPermissionHoldersAsync(tenantId);
        Assert.Equal(
            Receiving.SelectMany(r => NewCodes.Select(c => (r, c))).Order(),
            after.Order());

        // Down (local development) removes them from every tenant, so the Permission rows can go; Up restores them.
        await RunAsAdminAsync("008_crm_permissions_backfill_down");
        Assert.Empty(await NewPermissionHoldersAsync(tenantId));
        await RunAsAdminAsync("008_crm_permissions_backfill");
        Assert.Equal(after.Order(), (await NewPermissionHoldersAsync(tenantId)).Order());

        // Only the two new permissions were added: a permission the tenant removed from a template role stays removed.
        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.False(await (
            from rp in db.Set<RolePermission>()
            join r in db.Set<Role>() on rp.RoleId equals r.Id
            join p in db.Set<Permission>() on rp.PermissionId equals p.Id
            where r.TemplateCode == "SalesManager" && p.Code == "report.read"
            select rp).AnyAsync());

        // A tenant onboarded after the migration gets them straight from the templates.
        var (fresh, _) = await TestData.SeedTenantAsync(Sql, "Fresh " + Guid.NewGuid().ToString("N")[..10]);
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, fresh))
            await Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;");
        Assert.Equal(Receiving.SelectMany(r => NewCodes.Select(c => (r, c))).Order(), (await NewPermissionHoldersAsync(fresh)).Order());
    }

    private async Task RunAsAdminAsync(string script)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString);
        foreach (var batch in SqlScripts.GetBatches(script))
            await Db.ExecAsync(admin, batch);
    }

    /// <summary>(TemplateCode or role name, permission code) for every role of the tenant that holds one of the new permissions.</summary>
    private async Task<List<(string Role, string Code)>> NewPermissionHoldersAsync(Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        var rows = await Db.QueryAsync(conn, """
            SELECT COALESCE(r.TemplateCode, r.Name), p.Code
            FROM platform.RolePermission rp
            JOIN platform.Role r ON r.Id = rp.RoleId
            JOIN platform.Permission p ON p.Id = rp.PermissionId
            WHERE p.Code IN (N'crm.configure', N'campaign.manage')
            """);
        return [.. rows.Select(r => ((string)r[0]!, (string)r[1]!))];
    }

    [Fact]
    public async Task Consent_grants_are_select_and_insert_only()
    {
        var rows = await Db.QueryAsync(Sql.AdminConnectionString, """
            SELECT p.permission_name FROM sys.database_permissions p
            WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app') AND p.major_id = OBJECT_ID(N'crm.ContactConsent')
              AND p.state = N'G' AND p.minor_id = 0
            ORDER BY p.permission_name
            """);
        Assert.Equal(["INSERT", "SELECT"], rows.Select(r => (string)r[0]!));
        Assert.Equal("ReadInsert", await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'ContactConsent'"));
    }
}
