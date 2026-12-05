using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Ruling R14: claims that route pre-tenant traffic are not dp_app writes. Insert guards stop the app creating a verified domain
    /// or a linked user, column DENYs stop it verifying, renaming or re-linking one, and integration.InboundAddress becomes read-only
    /// to the app. The privileged writes are procedures EXECUTE-able by dp_platform only (granted in their repeatable scripts; not in
    /// security.ProcAccess, so usp_ApplyGrants never gives dp_app EXECUTE).
    /// </summary>
    public partial class RoutingClaims : Migration
    {
        private static readonly string[] Scripts =
        [
            "103_user_insert_guard", "104_usp_link_identity", "803_site_domain_insert_guard", "804_usp_verify_site_domain", "812_usp_inbound_address",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var script in Scripts)
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);

            migrationBuilder.Sql("UPDATE security.TableAccess SET AppAccess = N'ReadOnly' WHERE SchemaName = N'integration' AND TableName = N'InboundAddress';");
            migrationBuilder.Sql("""
                INSERT security.ColumnDeny (SchemaName, TableName, ColumnName, Permission) VALUES
                    (N'web', N'SiteDomain', N'VerifiedAt', N'UPDATE'),
                    (N'web', N'SiteDomain', N'Hostname', N'UPDATE'),
                    (N'platform', N'User', N'IdentityProviderSubject', N'UPDATE');
                """);
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE security.ColumnDeny
                WHERE (SchemaName = N'web' AND TableName = N'SiteDomain' AND ColumnName IN (N'VerifiedAt', N'Hostname'))
                   OR (SchemaName = N'platform' AND TableName = N'User' AND ColumnName = N'IdentityProviderSubject');
                """);
            migrationBuilder.Sql("UPDATE security.TableAccess SET AppAccess = N'ReadWrite' WHERE SchemaName = N'integration' AND TableName = N'InboundAddress';");
            migrationBuilder.Sql("""
                DROP PROCEDURE IF EXISTS integration.usp_RetireInboundAddress;
                DROP PROCEDURE IF EXISTS integration.usp_AssignInboundAddress;
                DROP PROCEDURE IF EXISTS web.usp_VerifySiteDomain;
                DROP TRIGGER IF EXISTS web.trg_SiteDomain_InsertGuard;
                DROP PROCEDURE IF EXISTS platform.usp_LinkIdentity;
                DROP TRIGGER IF EXISTS platform.trg_User_InsertGuard;
                """);
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
