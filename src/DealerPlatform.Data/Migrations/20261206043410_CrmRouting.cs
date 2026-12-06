using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 6 (amended in fix round 1, ruling R22, before the branch was shared). <c>crm.LeadRoutingRule</c>: per-rooftop lead
    /// routing rules; composite tenant FKs to Rooftop, LeadSource and Team (sales and BDC); one live rule per (rooftop, priority).
    /// <c>crm.LeadRoutingCursor</c>: each rule's round-robin cursors (Kind Sales|Bdc, LastUserId), one row per (rule, kind), moved by
    /// <c>LeadRouter</c> under the rule row's lock, kept off the rule so routing never changes its RowVersion. Manifest: both
    /// <c>ReadWrite</c> for dp_app (rules are soft-deleted; cursors are upserted, never deleted), under the tenant policies.
    /// </summary>
    public partial class CrmRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LeadRoutingRule",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Priority = table.Column<int>(type: "int", nullable: false),
                    MatchCategory = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    MatchLeadType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    MatchLeadSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TeamId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AlsoAssignBdc = table.Column<bool>(type: "bit", nullable: false),
                    BdcTeamId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeadRoutingRule", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LeadRoutingRule_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_LeadSource_TenantId_MatchLeadSourceId",
                        columns: x => new { x.TenantId, x.MatchLeadSourceId },
                        principalSchema: "crm",
                        principalTable: "LeadSource",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_Team_TenantId_BdcTeamId",
                        columns: x => new { x.TenantId, x.BdcTeamId },
                        principalSchema: "platform",
                        principalTable: "Team",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_Team_TenantId_TeamId",
                        columns: x => new { x.TenantId, x.TeamId },
                        principalSchema: "platform",
                        principalTable: "Team",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LeadRoutingCursor",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RuleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    LastUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeadRoutingCursor", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LeadRoutingCursor_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_LeadRoutingCursor_LeadRoutingRule_TenantId_RuleId",
                        columns: x => new { x.TenantId, x.RuleId },
                        principalSchema: "crm",
                        principalTable: "LeadRoutingRule",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeadRoutingCursor_User_TenantId_LastUserId",
                        columns: x => new { x.TenantId, x.LastUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingCursor_TenantId_LastUserId",
                schema: "crm",
                table: "LeadRoutingCursor",
                columns: new[] { "TenantId", "LastUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingCursor_TenantId_RuleId",
                schema: "crm",
                table: "LeadRoutingCursor",
                columns: new[] { "TenantId", "RuleId" });

            migrationBuilder.CreateIndex(
                name: "UX_LeadRoutingCursor_Rule_Kind",
                schema: "crm",
                table: "LeadRoutingCursor",
                columns: new[] { "TenantId", "RuleId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_BdcTeamId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "BdcTeamId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_MatchLeadSourceId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "MatchLeadSourceId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_RooftopId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_TeamId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "TeamId" });

            migrationBuilder.CreateIndex(
                name: "UX_LeadRoutingRule_Rooftop_Priority",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "RooftopId", "Priority" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'LeadRoutingRule', N'ReadWrite'), (N'crm', N'LeadRoutingCursor', N'ReadWrite');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest rows and the policy predicates go before the tables (policies are schema-bound).
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName IN (N'LeadRoutingRule', N'LeadRoutingCursor');");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'LeadRoutingCursor';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'LeadRoutingRule';");

            migrationBuilder.DropTable(
                name: "LeadRoutingCursor",
                schema: "crm");

            migrationBuilder.DropTable(
                name: "LeadRoutingRule",
                schema: "crm");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
