using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 5: provider connections and envelope-encrypted, write-only secrets (spec 7.3). New tables, under RLS with composite tenant FKs:
    /// <list type="bullet">
    /// <item><c>integration.ProviderConnection</c> (IAudited; manifest ReadWrite): a tenant's or rooftop's Twilio / SendGrid account, its
    /// non-secret config and its secret's version, hint, set-at and set-by. One active connection per (tenant, rooftop-or-tenant, channel).</item>
    /// <item><c>integration.ProviderSender</c> (IAudited; manifest ReadWrite): what a rooftop sends from.</item>
    /// <item><c>integration.ProviderConnectionSecret</c> (not audited; manifest ProcOnly): the encrypted credential versions. dp_app reaches it only
    /// through <c>integration.usp_PutProviderConnectionSecret</c> and <c>usp_GetProviderConnectionSecret</c> (Repeatable/820, security.ProcAccess).
    /// dp_platform (the ops endpoints) may also EXECUTE the put (granted in the repeatable), but is DENIED EXECUTE on the get here: an operator
    /// session never reads a secret back, although dp_platform inherits dp_app's EXECUTE. <c>usp_ApplyGrants</c> touches only dp_app, so the DENY
    /// stands; it goes with the procedure on Down.</item>
    /// </list>
    /// </summary>
    public partial class IntegrationProviderConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProviderConnection",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Provider = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Ownership = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ConfigJson = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    LastVerifiedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    SecretVersion = table.Column<int>(type: "int", nullable: false),
                    SecretHint = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: true),
                    SecretSetAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    SecretSetBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderConnection", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ProviderConnection_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_ProviderConnection_ConfigJson", "ISJSON([ConfigJson]) = 1 AND LEFT(LTRIM([ConfigJson]), 1) = N'{'");
                    table.CheckConstraint("CK_ProviderConnection_SecretVersion", "[SecretVersion] >= 0");
                    table.ForeignKey(
                        name: "FK_ProviderConnection_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProviderConnectionSecret",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    EncryptionKeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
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
                    table.PrimaryKey("PK_ProviderConnectionSecret", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ProviderConnectionSecret_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_ProviderConnectionSecret_Version", "[Version] >= 1");
                    table.ForeignKey(
                        name: "FK_ProviderConnectionSecret_ProviderConnection_TenantId_ConnectionId",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "integration",
                        principalTable: "ProviderConnection",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProviderSender",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Address = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    IsDefault = table.Column<bool>(type: "bit", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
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
                    table.PrimaryKey("PK_ProviderSender", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ProviderSender_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ProviderSender_ProviderConnection_TenantId_ConnectionId",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "integration",
                        principalTable: "ProviderConnection",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProviderSender_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderConnection_TenantId_RooftopId",
                schema: "integration",
                table: "ProviderConnection",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_ProviderConnection_Active",
                schema: "integration",
                table: "ProviderConnection",
                columns: new[] { "TenantId", "RooftopId", "Channel" },
                unique: true,
                filter: "[Status] = N'Active'");

            migrationBuilder.CreateIndex(
                name: "IX_ProviderConnectionSecret_TenantId_ConnectionId",
                schema: "integration",
                table: "ProviderConnectionSecret",
                columns: new[] { "TenantId", "ConnectionId" });

            migrationBuilder.CreateIndex(
                name: "UX_ProviderConnectionSecret_Connection_Version",
                schema: "integration",
                table: "ProviderConnectionSecret",
                columns: new[] { "TenantId", "ConnectionId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProviderSender_TenantId_ConnectionId",
                schema: "integration",
                table: "ProviderSender",
                columns: new[] { "TenantId", "ConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderSender_TenantId_RooftopId",
                schema: "integration",
                table: "ProviderSender",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_ProviderSender_Default",
                schema: "integration",
                table: "ProviderSender",
                columns: new[] { "TenantId", "RooftopId", "Channel" },
                unique: true,
                filter: "[IsDefault] = 1");

            foreach (var batch in SqlScripts.GetBatches("820_usp_provider_connection_secret"))
                migrationBuilder.Sql(batch);
            migrationBuilder.Sql("DENY EXECUTE ON OBJECT::integration.usp_GetProviderConnectionSecret TO dp_platform;");
            migrationBuilder.Sql("""
                INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
                    (N'integration', N'ProviderConnection', N'ReadWrite'),
                    (N'integration', N'ProviderSender', N'ReadWrite'),
                    (N'integration', N'ProviderConnectionSecret', N'ProcOnly');
                """);
            migrationBuilder.Sql("""
                INSERT security.ProcAccess (SchemaName, ProcName) VALUES
                    (N'integration', N'usp_GetProviderConnectionSecret'),
                    (N'integration', N'usp_PutProviderConnectionSecret');
                """);
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'integration' AND ProcName IN (N'usp_GetProviderConnectionSecret', N'usp_PutProviderConnectionSecret');");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'integration' AND TableName IN (N'ProviderConnection', N'ProviderSender', N'ProviderConnectionSecret');");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS integration.usp_GetProviderConnectionSecret;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS integration.usp_PutProviderConnectionSecret;");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'ProviderConnectionSecret';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'ProviderSender';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'ProviderConnection';");

            migrationBuilder.DropTable(
                name: "ProviderConnectionSecret",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "ProviderSender",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "ProviderConnection",
                schema: "integration");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
