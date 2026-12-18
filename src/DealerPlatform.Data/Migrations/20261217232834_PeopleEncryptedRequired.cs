using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// People data encryption Task 7, rollout step (c): <c>platform.User</c> keeps a person's name and address only as ciphertext and
    /// fingerprint. First the conversion guard (<c>011_people_conversion_guard</c>: THROW 50160 when any person of any dealership is not fully
    /// converted, so nothing below runs). Then the four people columns become NOT NULL (no default: a person without them is refused), the
    /// filtered fingerprint index is replaced by an unfiltered unique <c>UX_User_Tenant_EmailFingerprint</c>, the plain unique index
    /// <c>IX_User_TenantId_Email</c> is dropped, and the plain <c>Email</c> and <c>DisplayName</c> get the default <c>N''</c> (the application no
    /// longer writes them). The scaffolded DropColumn of the two plain columns was removed by hand: Task 8 drops them. The scaffolded
    /// defaultValue of the four AlterColumn calls was removed by hand too (it would fill NULLs with empty values and add a default).
    /// Down restores step (a)'s schema (nullable columns, filtered index, plain index, no defaults).
    /// </summary>
    public partial class PeopleEncryptedRequired : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var batch in SqlScripts.GetBatches("011_people_conversion_guard"))
                migrationBuilder.Sql(batch);

            migrationBuilder.DropIndex(
                name: "IX_User_TenantId_Email",
                schema: "platform",
                table: "User");

            migrationBuilder.DropIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User");

            migrationBuilder.AlterColumn<string>(
                name: "EncryptionKeyId",
                schema: "platform",
                table: "User",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "platform",
                table: "User",
                type: "binary(32)",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "binary(32)",
                oldNullable: true);

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<byte[]>(
                name: "DisplayNameEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(max)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User",
                columns: new[] { "TenantId", "EmailFingerprint" },
                unique: true);

            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD CONSTRAINT DF_User_Email DEFAULT N'' FOR Email;");
            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD CONSTRAINT DF_User_DisplayName DEFAULT N'' FOR DisplayName;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_DisplayName;");
            migrationBuilder.Sql("ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_Email;");

            migrationBuilder.DropIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User");

            migrationBuilder.AlterColumn<string>(
                name: "EncryptionKeyId",
                schema: "platform",
                table: "User",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100);

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "platform",
                table: "User",
                type: "binary(32)",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "binary(32)");

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(max)");

            migrationBuilder.AlterColumn<byte[]>(
                name: "DisplayNameEncrypted",
                schema: "platform",
                table: "User",
                type: "varbinary(max)",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(max)");

            migrationBuilder.CreateIndex(
                name: "IX_User_TenantId_Email",
                schema: "platform",
                table: "User",
                columns: new[] { "TenantId", "Email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_User_Tenant_EmailFingerprint",
                schema: "platform",
                table: "User",
                columns: new[] { "TenantId", "EmailFingerprint" },
                unique: true,
                filter: "[EmailFingerprint] IS NOT NULL");
        }
    }
}
