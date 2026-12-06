using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 3, fix round 1.
    /// <list type="bullet">
    /// <item>R13: <c>platform.TenantSetting.RooftopId</c> (composite FK (TenantId, RooftopId) → Rooftop): a rooftop row overrides the
    /// tenant row. The (TenantId, Key) unique index becomes two filtered ones: (TenantId, Key) WHERE RooftopId IS NULL and
    /// (TenantId, RooftopId, Key) WHERE RooftopId IS NOT NULL. Existing rows are tenant rows (RooftopId NULL), so
    /// <c>usp_CreateTenant</c>'s insert of the TimeZone row is unchanged (nothing upserts on (TenantId, Key)).</item>
    /// <item>Contact points: the database enforces one live (IsDeleted = 0) copy of an address/number per customer and one live
    /// primary email and phone per customer (filtered unique indexes); the API answers a violation 409.</item>
    /// </list>
    /// </summary>
    public partial class RooftopSettingsContactPointUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TenantSetting_TenantId_Key",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.AddColumn<Guid>(
                name: "RooftopId",
                schema: "platform",
                table: "TenantSetting",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TenantSetting_TenantId_RooftopId",
                schema: "platform",
                table: "TenantSetting",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_TenantSetting_Tenant_Key",
                schema: "platform",
                table: "TenantSetting",
                columns: new[] { "TenantId", "Key" },
                unique: true,
                filter: "[RooftopId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_TenantSetting_Tenant_Rooftop_Key",
                schema: "platform",
                table: "TenantSetting",
                columns: new[] { "TenantId", "RooftopId", "Key" },
                unique: true,
                filter: "[RooftopId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_CustomerPhone_Customer_Number",
                schema: "crm",
                table: "CustomerPhone",
                columns: new[] { "TenantId", "CustomerId", "Number" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UX_CustomerPhone_Customer_Primary",
                schema: "crm",
                table: "CustomerPhone",
                columns: new[] { "TenantId", "CustomerId" },
                unique: true,
                filter: "[IsPrimary] = 1 AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UX_CustomerEmail_Customer_Address",
                schema: "crm",
                table: "CustomerEmail",
                columns: new[] { "TenantId", "CustomerId", "Address" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UX_CustomerEmail_Customer_Primary",
                schema: "crm",
                table: "CustomerEmail",
                columns: new[] { "TenantId", "CustomerId" },
                unique: true,
                filter: "[IsPrimary] = 1 AND [IsDeleted] = 0");

            migrationBuilder.AddForeignKey(
                name: "FK_TenantSetting_Rooftop_TenantId_RooftopId",
                schema: "platform",
                table: "TenantSetting",
                columns: new[] { "TenantId", "RooftopId" },
                principalSchema: "platform",
                principalTable: "Rooftop",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TenantSetting_Rooftop_TenantId_RooftopId",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.DropIndex(
                name: "IX_TenantSetting_TenantId_RooftopId",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.DropIndex(
                name: "UX_TenantSetting_Tenant_Key",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.DropIndex(
                name: "UX_TenantSetting_Tenant_Rooftop_Key",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.DropIndex(
                name: "UX_CustomerPhone_Customer_Number",
                schema: "crm",
                table: "CustomerPhone");

            migrationBuilder.DropIndex(
                name: "UX_CustomerPhone_Customer_Primary",
                schema: "crm",
                table: "CustomerPhone");

            migrationBuilder.DropIndex(
                name: "UX_CustomerEmail_Customer_Address",
                schema: "crm",
                table: "CustomerEmail");

            migrationBuilder.DropIndex(
                name: "UX_CustomerEmail_Customer_Primary",
                schema: "crm",
                table: "CustomerEmail");

            migrationBuilder.DropColumn(
                name: "RooftopId",
                schema: "platform",
                table: "TenantSetting");

            migrationBuilder.CreateIndex(
                name: "IX_TenantSetting_TenantId_Key",
                schema: "platform",
                table: "TenantSetting",
                columns: new[] { "TenantId", "Key" },
                unique: true);
        }
    }
}
