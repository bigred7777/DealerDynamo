using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 4: contract entitlements (spec 7.5, 7.9). New <c>platform.TenantEntitlement</c> (IAudited; RLS on TenantId; composite FK
    /// to Rooftop; CHECK that an end is not before the start). Grants:
    /// <list type="bullet">
    /// <item>dp_app: manifest <c>ReadOnly</c> (SELECT only), so the dealer API and the Workers can resolve entitlements but never write one.</item>
    /// <item>dp_platform (the ops endpoints): INSERT, and UPDATE of <c>EffectiveTo</c> plus the update stamps only. No DELETE: an
    /// entitlement is ended, never removed, and its terms never change. <c>usp_ApplyGrants</c> touches only dp_app, so these direct grants
    /// stand; they go with the table on Down.</item>
    /// </list>
    /// </summary>
    public partial class PlatformEntitlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TenantEntitlement",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Key = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    EffectiveFrom = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    EffectiveTo = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ContractRef = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantEntitlement", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_TenantEntitlement_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_TenantEntitlement_Period", "[EffectiveTo] IS NULL OR [EffectiveTo] >= [EffectiveFrom]");
                    table.ForeignKey(
                        name: "FK_TenantEntitlement_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TenantEntitlement_Tenant_Key_Rooftop_From",
                schema: "platform",
                table: "TenantEntitlement",
                columns: new[] { "TenantId", "Key", "RooftopId", "EffectiveFrom" });

            migrationBuilder.CreateIndex(
                name: "IX_TenantEntitlement_TenantId_RooftopId",
                schema: "platform",
                table: "TenantEntitlement",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'platform', N'TenantEntitlement', N'ReadOnly');");
            migrationBuilder.Sql("GRANT INSERT ON OBJECT::platform.TenantEntitlement TO dp_platform;");
            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.TenantEntitlement ([EffectiveTo], [UpdatedAt], [UpdatedBy]) TO dp_platform;");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'TenantEntitlement';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'platform', N'TenantEntitlement';");

            migrationBuilder.DropTable(
                name: "TenantEntitlement",
                schema: "platform");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
