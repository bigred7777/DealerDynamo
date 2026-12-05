using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class CreditRecordRooftopFks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CreditReport_TenantId_RooftopId",
                schema: "fi",
                table: "CreditReport",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditApplication_TenantId_RooftopId",
                schema: "fi",
                table: "CreditApplication",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCheck_TenantId_RooftopId",
                schema: "fi",
                table: "ComplianceCheck",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.AddForeignKey(
                name: "FK_ComplianceCheck_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "ComplianceCheck",
                columns: new[] { "TenantId", "RooftopId" },
                principalSchema: "platform",
                principalTable: "Rooftop",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CreditApplication_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "CreditApplication",
                columns: new[] { "TenantId", "RooftopId" },
                principalSchema: "platform",
                principalTable: "Rooftop",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CreditReport_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "CreditReport",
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
                name: "FK_ComplianceCheck_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "ComplianceCheck");

            migrationBuilder.DropForeignKey(
                name: "FK_CreditApplication_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "CreditApplication");

            migrationBuilder.DropForeignKey(
                name: "FK_CreditReport_Rooftop_TenantId_RooftopId",
                schema: "fi",
                table: "CreditReport");

            migrationBuilder.DropIndex(
                name: "IX_CreditReport_TenantId_RooftopId",
                schema: "fi",
                table: "CreditReport");

            migrationBuilder.DropIndex(
                name: "IX_CreditApplication_TenantId_RooftopId",
                schema: "fi",
                table: "CreditApplication");

            migrationBuilder.DropIndex(
                name: "IX_ComplianceCheck_TenantId_RooftopId",
                schema: "fi",
                table: "ComplianceCheck");
        }
    }
}
