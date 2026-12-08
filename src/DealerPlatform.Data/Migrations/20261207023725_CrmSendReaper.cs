using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 2: the two-phase send of system texts on <c>crm.SystemSmsRequest</c>. Purely additive (ruling R5, rolling-deploy safety):
    /// <c>ProviderMessageId</c> keeps its name, index and data as the inbound key. Added: <c>OutboundProviderMessageId</c> (nvarchar(200),
    /// null: the reply's provider id), <c>SendAttempt</c> (int, not null, default 0), <c>SendingStartedAt</c> and <c>SendLeaseUntil</c>
    /// (datetime2(3), null), <c>FromAddress</c> (nvarchar(32), null) and <c>BodyHash</c> (binary(32), null) for the reaper's lookup, and
    /// <c>FailedAt</c> (datetime2(3), null) and <c>FailureReason</c> (nvarchar(100), null). No grant change (already ReadWrite for dp_app).
    /// </summary>
    public partial class CrmSendReaper : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.AddColumn<string>(
                name: "FromAddress",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OutboundProviderMessageId",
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
                name: "SendLeaseUntil",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendingStartedAt",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BodyHash",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "FailedAt",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "FromAddress",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "OutboundProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "SendAttempt",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "SendLeaseUntil",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "SendingStartedAt",
                schema: "crm",
                table: "SystemSmsRequest");
        }
    }
}
