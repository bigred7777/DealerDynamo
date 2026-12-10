using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 5 Task 6: impersonation sessions with scoped writes. New <c>platform.ImpersonationSession</c> (tenant-scoped: RLS on TenantId
    /// through <c>usp_RebuildTenantPolicies</c>, filter and block predicates; CHECKs that a session expires after it starts and at most 8
    /// hours after, has a reason, and does not end before it starts). Grants (security-relevant: a session is what turns the read-only
    /// impersonation header into a write):
    /// <list type="bullet">
    /// <item>dp_app: manifest <c>None</c>, so the tenant-user login can neither read nor write a session, even its own tenant's.</item>
    /// <item>dp_platform (the ops endpoints and the API's session check), inline because <c>usp_ApplyGrants</c> manages dp_app only
    /// (Sql/README.md, "Grants outside the manifests"): SELECT, INSERT, and UPDATE of <c>ExpiresAt</c> (renew), <c>EndedAt</c> (end) and the
    /// update stamps only. No DELETE: a session is ended, never removed; its operator, reason and start never change. Its membership of
    /// dp_app grants nothing on this table. The grants go with the table on Down.</item>
    /// </list>
    /// <c>platform.AuditLog</c> gains <c>OperatorSubject nvarchar(200) NULL</c> and <c>ImpersonationSessionId uniqueidentifier NULL</c>
    /// (additive; existing rows stay null; AuditLog stays ReadInsert, whose table-level INSERT covers the new columns). Down removes the
    /// manifest row and policy before the table, then the columns, and re-applies grants.
    /// </summary>
    public partial class PlatformImpersonationSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ImpersonationSessionId",
                schema: "platform",
                table: "AuditLog",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OperatorSubject",
                schema: "platform",
                table: "AuditLog",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ImpersonationSession",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperatorSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImpersonationSession", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ImpersonationSession_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_ImpersonationSession_Ended", "[EndedAt] IS NULL OR [EndedAt] >= [StartedAt]");
                    table.CheckConstraint("CK_ImpersonationSession_Expiry", "[ExpiresAt] > [StartedAt] AND [ExpiresAt] <= DATEADD(HOUR, 8, [StartedAt])");
                    table.CheckConstraint("CK_ImpersonationSession_Reason", "LEN([Reason]) >= 1");
                });

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'platform', N'ImpersonationSession', N'None');");
            migrationBuilder.Sql("GRANT SELECT, INSERT ON OBJECT::platform.ImpersonationSession TO dp_platform;");
            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.ImpersonationSession ([ExpiresAt], [EndedAt], [UpdatedAt], [UpdatedBy]) TO dp_platform;");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'ImpersonationSession';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'platform', N'ImpersonationSession';");

            migrationBuilder.DropTable(
                name: "ImpersonationSession",
                schema: "platform");

            migrationBuilder.DropColumn(
                name: "ImpersonationSessionId",
                schema: "platform",
                table: "AuditLog");

            migrationBuilder.DropColumn(
                name: "OperatorSubject",
                schema: "platform",
                table: "AuditLog");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
