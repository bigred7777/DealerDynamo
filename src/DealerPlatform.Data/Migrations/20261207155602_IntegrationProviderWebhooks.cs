using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 9 (spec 7.1, 7.3, 7.4): Twilio webhooks.
    /// <list type="bullet">
    /// <item><c>integration.ProviderWebhookRoute</c>: the SHA-256 of each connection's webhook route key to its tenant and connection, plus the
    /// key encrypted under the tenant's data key (the send adapter builds status callback URLs with it). Outside RLS
    /// (<c>security.RlsExclusion</c>) and ProcOnly, like <c>integration.InboundRoute</c>: written by <c>integration.usp_CreateProviderWebhookRoute</c>
    /// and read by <c>integration.usp_GetProviderWebhookRouteKey</c> (both as the tenant in SESSION_CONTEXT) and
    /// <c>integration.usp_ResolveProviderWebhook</c> (pre-tenant), all in Repeatable/821 and granted through <c>security.ProcAccess</c>.</item>
    /// <item><c>integration.ProviderEventReceipt</c>: processed callbacks (dedupe), under RLS, manifest ReadInsert.</item>
    /// <item><c>crm.Message</c> and <c>crm.SystemSmsRequest</c>: <c>PendingProviderStatus</c>, <c>PendingProviderErrorCode</c> and
    /// <c>PendingProviderMessageId</c> (a status callback that came before the send's outcome was recorded); <c>crm.SystemSmsRequest</c> also
    /// gets <c>ProviderFailureCode</c> and an index on <c>OutboundProviderMessageId</c> (callbacks match system texts by it). All nullable.</item>
    /// </list>
    /// </summary>
    public partial class IntegrationProviderWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PendingProviderErrorCode",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingProviderStatus",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderFailureCode",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingProviderErrorCode",
                schema: "crm",
                table: "Message",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingProviderMessageId",
                schema: "crm",
                table: "Message",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingProviderStatus",
                schema: "crm",
                table: "Message",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProviderEventReceipt",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Provider = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    EventId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderEventReceipt", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ProviderEventReceipt_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "ProviderWebhookRoute",
                schema: "integration",
                columns: table => new
                {
                    RouteKeyHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Provider = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    KeyCiphertext = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    EncryptionKeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    RetiredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderWebhookRoute", x => x.RouteKeyHash);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SystemSmsRequest_Tenant_OutboundProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                columns: new[] { "TenantId", "OutboundProviderMessageId" },
                filter: "[OutboundProviderMessageId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_ProviderEventReceipt_Event",
                schema: "integration",
                table: "ProviderEventReceipt",
                columns: new[] { "TenantId", "Provider", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProviderWebhookRoute_Id",
                schema: "integration",
                table: "ProviderWebhookRoute",
                column: "Id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_ProviderWebhookRoute_Active",
                schema: "integration",
                table: "ProviderWebhookRoute",
                columns: new[] { "TenantId", "ConnectionId" },
                unique: true,
                filter: "[RetiredAt] IS NULL");

            migrationBuilder.Sql("""
                INSERT security.RlsExclusion (SchemaName, TableName, Reason) VALUES
                    (N'integration', N'ProviderWebhookRoute', N'Pre-tenant provider webhook routing; read only through a usp_Resolve* procedure.');
                """);
            foreach (var batch in SqlScripts.GetBatches("821_usp_resolve_provider_webhook"))
                migrationBuilder.Sql(batch);
            migrationBuilder.Sql("""
                INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
                    (N'integration', N'ProviderWebhookRoute', N'ProcOnly'),
                    (N'integration', N'ProviderEventReceipt', N'ReadInsert');
                """);
            migrationBuilder.Sql("""
                INSERT security.ProcAccess (SchemaName, ProcName) VALUES
                    (N'integration', N'usp_CreateProviderWebhookRoute'),
                    (N'integration', N'usp_GetProviderWebhookRouteKey'),
                    (N'integration', N'usp_ResolveProviderWebhook');
                """);
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'integration' AND ProcName IN (N'usp_CreateProviderWebhookRoute', N'usp_GetProviderWebhookRouteKey', N'usp_ResolveProviderWebhook');");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'integration' AND TableName IN (N'ProviderWebhookRoute', N'ProviderEventReceipt');");
            migrationBuilder.Sql("DELETE security.RlsExclusion WHERE SchemaName = N'integration' AND TableName = N'ProviderWebhookRoute';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS integration.usp_CreateProviderWebhookRoute;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS integration.usp_GetProviderWebhookRouteKey;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS integration.usp_ResolveProviderWebhook;");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'ProviderEventReceipt';");

            migrationBuilder.DropTable(
                name: "ProviderEventReceipt",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "ProviderWebhookRoute",
                schema: "integration");

            migrationBuilder.DropIndex(
                name: "IX_SystemSmsRequest_Tenant_OutboundProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "PendingProviderErrorCode",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "PendingProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "PendingProviderStatus",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "ProviderFailureCode",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "PendingProviderErrorCode",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "PendingProviderMessageId",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "PendingProviderStatus",
                schema: "crm",
                table: "Message");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
