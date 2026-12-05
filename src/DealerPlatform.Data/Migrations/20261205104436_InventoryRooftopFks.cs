using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class InventoryRooftopFks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_FloorPlanUnit_FloorPlanLine_TenantId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit");

            migrationBuilder.DropForeignKey(
                name: "FK_InventoryFeedRun_InventoryFeed_TenantId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun");

            migrationBuilder.DropIndex(
                name: "IX_InventoryFeedRun_TenantId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_InventoryFeed_Tenant_Rooftop_Id",
                schema: "inventory",
                table: "InventoryFeed",
                columns: new[] { "TenantId", "RooftopId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_FloorPlanLine_Tenant_Rooftop_Id",
                schema: "inventory",
                table: "FloorPlanLine",
                columns: new[] { "TenantId", "RooftopId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeedRun_TenantId_RooftopId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "RooftopId", "InventoryFeedId" });

            migrationBuilder.CreateIndex(
                name: "IX_FloorPlanUnit_TenantId_RooftopId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "RooftopId", "FloorPlanLineId" });

            migrationBuilder.AddForeignKey(
                name: "FK_FloorPlanUnit_FloorPlanLine_TenantId_RooftopId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "RooftopId", "FloorPlanLineId" },
                principalSchema: "inventory",
                principalTable: "FloorPlanLine",
                principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_InventoryFeedRun_InventoryFeed_TenantId_RooftopId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "RooftopId", "InventoryFeedId" },
                principalSchema: "inventory",
                principalTable: "InventoryFeed",
                principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_FloorPlanUnit_FloorPlanLine_TenantId_RooftopId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit");

            migrationBuilder.DropForeignKey(
                name: "FK_InventoryFeedRun_InventoryFeed_TenantId_RooftopId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun");

            migrationBuilder.DropIndex(
                name: "IX_InventoryFeedRun_TenantId_RooftopId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_InventoryFeed_Tenant_Rooftop_Id",
                schema: "inventory",
                table: "InventoryFeed");

            migrationBuilder.DropIndex(
                name: "IX_FloorPlanUnit_TenantId_RooftopId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_FloorPlanLine_Tenant_Rooftop_Id",
                schema: "inventory",
                table: "FloorPlanLine");

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeedRun_TenantId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "InventoryFeedId" });

            migrationBuilder.AddForeignKey(
                name: "FK_FloorPlanUnit_FloorPlanLine_TenantId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "FloorPlanLineId" },
                principalSchema: "inventory",
                principalTable: "FloorPlanLine",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_InventoryFeedRun_InventoryFeed_TenantId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "InventoryFeedId" },
                principalSchema: "inventory",
                principalTable: "InventoryFeed",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }
    }
}
