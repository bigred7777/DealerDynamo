using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// People data encryption Task 1, rollout step (a), additive only: <c>platform.User</c> gains the nullable <c>EmailEncrypted</c>,
    /// <c>DisplayNameEncrypted</c>, <c>EncryptionKeyId</c> and <c>EmailFingerprint</c> with the filtered unique index
    /// <c>UX_User_Tenant_EmailFingerprint</c>; new table <c>platform.TenantFingerprintKey</c> (one per dealership, under RLS, manifest
    /// <c>ReadInsert</c>). Repeatable <c>119_usp_create_tenant_v2</c> creates <c>platform.usp_CreateTenantV2</c> (EXECUTE for dp_platform beside
    /// it; never in security.ProcAccess). It calls <c>identity.usp_CreateInviteV2</c>, which the Accounts migration
    /// <c>IdentityInviteFingerprint</c> creates later (deferred name resolution, as for usp_CreateTenant); the migrator re-applies every
    /// repeatable at HEAD once both chains have run. Nothing reads or writes the new columns yet. Down drops the procedure, the manifest row,
    /// the policy membership, the table, the index and the columns, and re-applies grants.
    /// </summary>
    public partial class PeopleEncryptedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "DisplayNameEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "EmailEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "platform",
                table: "User",
                type: "binary(32)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EncryptionKeyId",
                schema: "platform",
                table: "User",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TenantFingerprintKey",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    WrappedKey = table.Column<byte[]>(type: "varbinary(512)", nullable: false),
                    KekId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ActivatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantFingerprintKey", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_TenantFingerprintKey_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User",
                columns: new[] { "TenantId", "EmailFingerprint" },
                unique: true,
                filter: "[EmailFingerprint] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_TenantFingerprintKey_Tenant",
                schema: "platform",
                table: "TenantFingerprintKey",
                column: "TenantId",
                unique: true);

            foreach (var batch in SqlScripts.GetBatches("119_usp_create_tenant_v2"))
                migrationBuilder.Sql(batch);

            // Insert-only for dp_app, like platform.TenantDataKey: a dealership's one fingerprint key is never changed or removed by the app.
            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'platform', N'TenantFingerprintKey', N'ReadInsert');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The procedure, the manifest row and the policy go before the table (policies are schema-bound).
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_CreateTenantV2;");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'TenantFingerprintKey';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'platform', N'TenantFingerprintKey';");

            migrationBuilder.DropTable(
                name: "TenantFingerprintKey",
                schema: "platform");

            migrationBuilder.DropIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User");

            migrationBuilder.DropColumn(
                name: "DisplayNameEncrypted",
                schema: "platform",
                table: "User");

            migrationBuilder.DropColumn(
                name: "EmailEncrypted",
                schema: "platform",
                table: "User");

            migrationBuilder.DropColumn(
                name: "EmailFingerprint",
                schema: "platform",
                table: "User");

            migrationBuilder.DropColumn(
                name: "EncryptionKeyId",
                schema: "platform",
                table: "User");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
