using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 6. <c>crm.LeadRoutingRule</c>: per-rooftop lead routing rules with round-robin cursors
    /// (<c>LastAssignedUserId</c>, <c>LastBdcUserId</c>) that <c>LeadRouter</c> moves under a row lock. Composite tenant FKs to
    /// Rooftop, LeadSource, Team (sales and BDC) and User (the cursors); one live rule per (rooftop, priority). Manifest:
    /// <c>ReadWrite</c> for dp_app (rules are soft-deleted, never deleted), under the tenant policies.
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
                    LastAssignedUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LastBdcUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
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
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_User_TenantId_LastAssignedUserId",
                        columns: x => new { x.TenantId, x.LastAssignedUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeadRoutingRule_User_TenantId_LastBdcUserId",
                        columns: x => new { x.TenantId, x.LastBdcUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_BdcTeamId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "BdcTeamId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_LastAssignedUserId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "LastAssignedUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeadRoutingRule_TenantId_LastBdcUserId",
                schema: "crm",
                table: "LeadRoutingRule",
                columns: new[] { "TenantId", "LastBdcUserId" });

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

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'LeadRoutingRule', N'ReadWrite');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest row and the policy predicates go before the table (policies are schema-bound).
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'LeadRoutingRule';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'LeadRoutingRule';");

            migrationBuilder.DropTable(
                name: "LeadRoutingRule",
                schema: "crm");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
