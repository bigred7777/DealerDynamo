using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 3. <c>crm.Customer.PossibleDuplicate</c> (set when matching was ambiguous) and a company-name search index; the
    /// <c>crm.configure</c> and <c>campaign.manage</c> permissions, appended to the seed (no existing id moves) and linked to the
    /// SalesManager, GeneralManager and GroupAdmin templates; and the backfill that gives exactly those two permissions to existing
    /// tenants' roles copied from those templates (<c>Sql/008_crm_permissions_backfill.sql</c>). Consent stays append-only in the
    /// database (ruling R1): <c>crm.ContactConsent</c> has been <c>ReadInsert</c> (dp_app SELECT, INSERT) since the Crm migration;
    /// this migration refuses to run if that manifest row ever drifted, then re-applies the grants.
    /// </summary>
    public partial class CrmCustomers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PossibleDuplicate",
                schema: "crm",
                table: "Customer",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.InsertData(
                schema: "platform",
                table: "Permission",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "Description", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000001-5eed-4000-8000-000000000020"), "crm.configure", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Configure lead sources, routing rules, sales processes and message templates", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000021"), "campaign.manage", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Create and send marketing campaigns", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "RoleTemplatePermission",
                columns: new[] { "Id", "CreatedAt", "CreatedBy", "PermissionId", "RoleTemplateId", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000003-5eed-4000-8000-000000000bd8"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000020"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bd9"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000021"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002348"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000020"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002349"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000021"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002730"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000020"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002731"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000021"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.CreateIndex(
                name: "IX_Customer_TenantId_CompanyName",
                schema: "crm",
                table: "Customer",
                columns: new[] { "TenantId", "CompanyName" });

            foreach (var batch in SqlScripts.GetBatches("008_crm_permissions_backfill"))
                migrationBuilder.Sql(batch);

            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM security.TableAccess
                               WHERE SchemaName = N'crm' AND TableName = N'ContactConsent' AND AppAccess = N'ReadInsert')
                    THROW 50080, N'CrmCustomers: crm.ContactConsent must be ReadInsert (append-only consent).', 1;
                """);
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Tenants' links to the two permissions first: the Permission rows below are referenced by them.
            foreach (var batch in SqlScripts.GetBatches("008_crm_permissions_backfill_down"))
                migrationBuilder.Sql(batch);

            migrationBuilder.DropIndex(
                name: "IX_Customer_TenantId_CompanyName",
                schema: "crm",
                table: "Customer");

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bd8"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bd9"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002348"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002349"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002730"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002731"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000020"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000021"));

            migrationBuilder.DropColumn(
                name: "PossibleDuplicate",
                schema: "crm",
                table: "Customer");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
