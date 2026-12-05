using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class Security : Migration
    {
        /// <summary>
        /// Frozen scripts (schema, predicate functions, roles, manifest rows) plus the security procedures every later migration
        /// EXECs (usp_RebuildTenantPolicies / usp_RemoveTableFromPolicies / usp_ApplyGrants). Those are repeatables, applied here
        /// at their HEAD definition (they reference only the security tables and catalog views, so they tolerate every older schema)
        /// and re-applied by the migrator on each deploy.
        /// </summary>
        private static readonly string[] Scripts =
        [
            "001_security_schema.sql",
            "002_rls_predicates.sql",
            "003_rebuild_tenant_policies.sql", // repeatable
            "004_db_roles.sql",
            "005_usp_apply_grants.sql",        // repeatable
            "005_table_access_manifest.sql",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var script in Scripts)
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Policies first: they schema-bind the predicate functions and every covered table.
            migrationBuilder.Sql("""
                DECLARE @sql nvarchar(max) =
                    (SELECT STRING_AGG(CAST(N'DROP SECURITY POLICY security.' + QUOTENAME(name) + N';' AS nvarchar(max)), N' ')
                     FROM sys.security_policies WHERE schema_id = SCHEMA_ID(N'security'));
                IF @sql IS NOT NULL EXEC sys.sp_executesql @sql;
                """);
            migrationBuilder.Sql("""
                DROP PROCEDURE IF EXISTS security.usp_ApplyGrants;
                DROP PROCEDURE IF EXISTS security.usp_RemoveTableFromPolicies;
                DROP PROCEDURE IF EXISTS security.usp_RebuildTenantPolicies;
                DROP FUNCTION IF EXISTS security.fn_TenantOrPlatformPredicate;
                DROP FUNCTION IF EXISTS security.fn_TenantOrRelayPredicate;
                DROP FUNCTION IF EXISTS security.fn_TenantPredicate;
                DROP TABLE IF EXISTS security.ColumnDeny;
                DROP TABLE IF EXISTS security.ProcAccess;
                DROP TABLE IF EXISTS security.TableAccess;
                DROP TABLE IF EXISTS security.RlsExclusion;
                """);
            migrationBuilder.Sql("DROP SCHEMA IF EXISTS security;");
            // Roles: remove members (environment logins, dp_platform, dp_migrator from db_owner), then drop.
            migrationBuilder.Sql("""
                DECLARE @sql nvarchar(max) =
                    (SELECT STRING_AGG(CAST(N'ALTER ROLE ' + QUOTENAME(r.name) + N' DROP MEMBER ' + QUOTENAME(m.name) + N';' AS nvarchar(max)), N' ')
                     FROM sys.database_role_members rm
                     JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                     JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
                     WHERE r.name IN (N'dp_app', N'dp_relay', N'dp_platform', N'dp_migrator')
                        OR (r.name = N'db_owner' AND m.name = N'dp_migrator'));
                IF @sql IS NOT NULL EXEC sys.sp_executesql @sql;
                DROP ROLE IF EXISTS dp_migrator;
                DROP ROLE IF EXISTS dp_platform;
                DROP ROLE IF EXISTS dp_relay;
                DROP ROLE IF EXISTS dp_app;
                """);
        }
    }
}
