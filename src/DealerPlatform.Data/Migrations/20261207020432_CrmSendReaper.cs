using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 2: the two-phase send of system texts on <c>crm.SystemSmsRequest</c>. The inbound provider id column
    /// <c>ProviderMessageId</c> is renamed <c>InboundProviderMessageId</c> (data kept; its unique index renamed
    /// <c>UX_SystemSmsRequest_Tenant_InboundProviderMessageId</c>), and <c>ProviderMessageId</c> is added again as the outbound reply's provider id
    /// (nvarchar(200), null), as on <c>crm.Message</c>. Claim columns: <c>SendAttempt</c> (int, not null, default 0), <c>SendingStartedAt</c>
    /// and <c>SendLeaseUntil</c> (datetime2(3), null), <c>FromAddress</c> (nvarchar(32), null) and <c>BodyHash</c> (binary(32), null) for the
    /// reaper's lookup; outcome columns <c>FailedAt</c> (datetime2(3), null) and <c>FailureReason</c> (nvarchar(100), null). Rows already sent
    /// keep <c>SentAt</c> and stay settled. No grant change (the table is already ReadWrite for dp_app).
    /// </summary>
    public partial class CrmSendReaper : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "ProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                newName: "InboundProviderMessageId");

            migrationBuilder.RenameIndex(
                name: "UX_SystemSmsRequest_Tenant_ProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                newName: "UX_SystemSmsRequest_Tenant_InboundProviderMessageId");

            migrationBuilder.AddColumn<string>(
                name: "ProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SendAttempt",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendingStartedAt",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendLeaseUntil",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FromAddress",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "BodyHash",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "binary(32)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FailedAt",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "FailureReason", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "FailedAt", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "BodyHash", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "FromAddress", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "SendLeaseUntil", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "SendingStartedAt", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "SendAttempt", schema: "crm", table: "SystemSmsRequest");
            migrationBuilder.DropColumn(name: "ProviderMessageId", schema: "crm", table: "SystemSmsRequest");

            migrationBuilder.RenameIndex(
                name: "UX_SystemSmsRequest_Tenant_InboundProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                newName: "UX_SystemSmsRequest_Tenant_ProviderMessageId");

            migrationBuilder.RenameColumn(
                name: "InboundProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                newName: "ProviderMessageId");
        }
    }
}
