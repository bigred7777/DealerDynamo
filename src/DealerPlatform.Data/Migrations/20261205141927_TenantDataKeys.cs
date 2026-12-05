using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class TenantDataKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TenantDataKey",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    WrappedKey = table.Column<byte[]>(type: "varbinary(512)", nullable: false),
                    KekId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ActivatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    RetiredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantDataKey", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_TenantDataKey_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TenantDataKey_TenantId_KeyId",
                schema: "platform",
                table: "TenantDataKey",
                columns: new[] { "TenantId", "KeyId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_TenantDataKey_Active",
                schema: "platform",
                table: "TenantDataKey",
                column: "TenantId",
                unique: true,
                filter: "[RetiredAt] IS NULL");

            // The repeatable is applied here because the ProcAccess row needs the procedure to exist; the migrator re-applies it at HEAD.
            foreach (var batch in SqlScripts.GetBatches("105_usp_retire_data_key"))
                migrationBuilder.Sql(batch);

            // Insert-only for dp_app; retiring a key goes through platform.usp_RetireDataKey.
            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'platform', N'TenantDataKey', N'ReadInsert');");
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'platform', N'usp_RetireDataKey');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest rows and the policy go before the table (policies are schema-bound).
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'platform' AND ProcName = N'usp_RetireDataKey';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'TenantDataKey';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'platform', N'TenantDataKey';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_RetireDataKey;");

            migrationBuilder.DropTable(
                name: "TenantDataKey",
                schema: "platform");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
