using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 13 (spec 7.8): <c>integration.MessagingSlug</c>, under RLS with a composite tenant FK: the dealer group's email slug (its
    /// sending subdomain <c>{tenantSlug}.{parent}</c>) and each rooftop's (the local part of its From address), written once at first use and
    /// never changed (manifest ReadInsert). A tenant slug is unique platform-wide, a rooftop slug within its tenant.
    /// </summary>
    public partial class IntegrationMessagingSlug : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MessagingSlug",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Slug = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingSlug", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_MessagingSlug_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_MessagingSlug_Slug", "LEN([Slug]) BETWEEN 1 AND 40 AND [Slug] NOT LIKE '%[^a-z0-9-]%' COLLATE Latin1_General_BIN2 AND [Slug] NOT LIKE '-%' AND [Slug] NOT LIKE '%-'");
                    table.ForeignKey(
                        name: "FK_MessagingSlug_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_MessagingSlug_RooftopSlug",
                schema: "integration",
                table: "MessagingSlug",
                columns: new[] { "TenantId", "Slug" },
                unique: true,
                filter: "[RooftopId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_MessagingSlug_TenantSlug",
                schema: "integration",
                table: "MessagingSlug",
                column: "Slug",
                unique: true,
                filter: "[RooftopId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_MessagingSlug_Unit",
                schema: "integration",
                table: "MessagingSlug",
                columns: new[] { "TenantId", "RooftopId" },
                unique: true);

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'integration', N'MessagingSlug', N'ReadInsert');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'integration' AND TableName = N'MessagingSlug';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'MessagingSlug';");

            migrationBuilder.DropTable(
                name: "MessagingSlug",
                schema: "integration");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
