using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// The account store in schema identity (global, outside RLS): Identity's user tables, the Data Protection key ring, invites
    /// and personal-data keys. Grants: dp_identity gets DML on the schema (and nothing else here); dp_app/dp_platform get
    /// nothing (TableAccess None), except that identity.Invite is ProcOnly and in security.RlsExclusion (it has a TenantId but
    /// is read before any tenant is known) and identity.usp_CreateInvite is in security.ProcAccess. Runs after the platform
    /// chain (security manifests, role dp_identity from IdentityLinkProcs).
    /// </summary>
    public partial class AccountStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "identity");

            // EF creates the schema as the migrating principal; procedures in it rely on ownership chaining to dbo-owned tables.
            migrationBuilder.Sql("ALTER AUTHORIZATION ON SCHEMA::[identity] TO dbo;");

            migrationBuilder.CreateTable(
                name: "Account",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IsPlatformOperator = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    NormalizedUserName = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    NormalizedEmail = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    EmailConfirmed = table.Column<bool>(type: "bit", nullable: false),
                    PasswordHash = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    SecurityStamp = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ConcurrencyStamp = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    PhoneNumber = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    PhoneNumberConfirmed = table.Column<bool>(type: "bit", nullable: false),
                    TwoFactorEnabled = table.Column<bool>(type: "bit", nullable: false),
                    LockoutEnd = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LockoutEnabled = table.Column<bool>(type: "bit", nullable: false),
                    AccessFailedCount = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Account", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DataProtectionKey",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    FriendlyName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Xml = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DataProtectionKey", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Invite",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<byte[]>(type: "varbinary(32)", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UsedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invite", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PersonalDataKey",
                schema: "identity",
                columns: table => new
                {
                    KeyId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ProtectedKey = table.Column<byte[]>(type: "varbinary(1024)", maxLength: 1024, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonalDataKey", x => x.KeyId);
                });

            migrationBuilder.CreateTable(
                name: "AccountClaim",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClaimType = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    ClaimValue = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountClaim", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AccountClaim_Account_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Account",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AccountLogin",
                schema: "identity",
                columns: table => new
                {
                    LoginProvider = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ProviderKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ProviderDisplayName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountLogin", x => new { x.LoginProvider, x.ProviderKey });
                    table.ForeignKey(
                        name: "FK_AccountLogin_Account_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Account",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AccountToken",
                schema: "identity",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LoginProvider = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Value = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountToken", x => new { x.UserId, x.LoginProvider, x.Name });
                    table.ForeignKey(
                        name: "FK_AccountToken_Account_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Account",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                schema: "identity",
                table: "Account",
                column: "NormalizedEmail",
                unique: true,
                filter: "[NormalizedEmail] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                schema: "identity",
                table: "Account",
                column: "NormalizedUserName",
                unique: true,
                filter: "[NormalizedUserName] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AccountClaim_UserId",
                schema: "identity",
                table: "AccountClaim",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_AccountLogin_UserId",
                schema: "identity",
                table: "AccountLogin",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Invite_Tenant_User",
                schema: "identity",
                table: "Invite",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "UX_Invite_TokenHash",
                schema: "identity",
                table: "Invite",
                column: "TokenHash",
                unique: true);

            foreach (var batch in SqlScripts.GetBatches("108_usp_create_invite"))
                migrationBuilder.Sql(batch);

            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::[identity] TO dp_identity;");
            migrationBuilder.Sql("DENY INSERT, UPDATE, DELETE ON OBJECT::[identity].[__AccountsMigrationsHistory] TO dp_identity;");
            // Invites are written only by identity.usp_CreateInvite and platform.usp_AcceptInviteLink (ownership chaining skips
            // this DENY); dp_identity reads them to find the invite for a token.
            migrationBuilder.Sql("DENY INSERT, UPDATE, DELETE ON OBJECT::[identity].[Invite] TO dp_identity;");

            migrationBuilder.Sql("""
                INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
                    (N'identity', N'__AccountsMigrationsHistory', N'None'),
                    (N'identity', N'Account',           N'None'),
                    (N'identity', N'AccountClaim',      N'None'),
                    (N'identity', N'AccountLogin',      N'None'),
                    (N'identity', N'AccountToken',      N'None'),
                    (N'identity', N'DataProtectionKey', N'None'),
                    (N'identity', N'PersonalDataKey',   N'None'),
                    (N'identity', N'Invite',            N'ProcOnly');
                """);
            migrationBuilder.Sql("""
                INSERT security.RlsExclusion (SchemaName, TableName, Reason) VALUES
                    (N'identity', N'Invite', N'Account-store invites; read by dp_identity before any tenant is known, written only through identity.usp_CreateInvite and platform.usp_AcceptInviteLink.');
                """);
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'identity', N'usp_CreateInvite');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest rows and grants go before the tables. The history table stays (EF keeps it); usp_ApplyGrants exempts it.
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'identity';");
            migrationBuilder.Sql("DELETE security.RlsExclusion WHERE SchemaName = N'identity';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'identity';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS [identity].usp_CreateInvite;");
            migrationBuilder.Sql("REVOKE INSERT, UPDATE, DELETE ON OBJECT::[identity].[__AccountsMigrationsHistory] FROM dp_identity;");
            migrationBuilder.Sql("REVOKE INSERT, UPDATE, DELETE ON OBJECT::[identity].[Invite] FROM dp_identity;");
            migrationBuilder.Sql("REVOKE SELECT, INSERT, UPDATE, DELETE ON SCHEMA::[identity] FROM dp_identity;");

            migrationBuilder.DropTable(
                name: "AccountClaim",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "AccountLogin",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "AccountToken",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "DataProtectionKey",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "Invite",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "PersonalDataKey",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "Account",
                schema: "identity");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
