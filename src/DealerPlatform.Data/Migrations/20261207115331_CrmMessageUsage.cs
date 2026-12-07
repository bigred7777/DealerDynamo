using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 7: <c>crm.MessageUsage</c> (spec 7.6), the per-rooftop, per-channel, per-period count of sent units that the allowance
    /// gate reads and <c>UsageMeter</c> increments. A tenant table under RLS with the composite tenant FK to <c>platform.Rooftop</c>; not
    /// audited; manifest ReadWrite. Unique on <c>(TenantId, RooftopId, Channel, PeriodStart)</c>, unfiltered, so the tenant-level row (no
    /// rooftop) is unique too.
    /// </summary>
    public partial class CrmMessageUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MessageUsage",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    Units = table.Column<int>(type: "int", nullable: false),
                    Alerted80At = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Alerted100At = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessageUsage", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_MessageUsage_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_MessageUsage_Units", "[Units] >= 0");
                    table.ForeignKey(
                        name: "FK_MessageUsage_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MessageUsage_TenantId_RooftopId",
                schema: "crm",
                table: "MessageUsage",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_MessageUsage_Period",
                schema: "crm",
                table: "MessageUsage",
                columns: new[] { "TenantId", "RooftopId", "Channel", "PeriodStart" },
                unique: true);

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'MessageUsage', N'ReadWrite');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'MessageUsage';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'MessageUsage';");

            migrationBuilder.DropTable(
                name: "MessageUsage",
                schema: "crm");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
