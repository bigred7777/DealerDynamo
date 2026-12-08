using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 1: the two-phase send's columns on <c>crm.Message</c>: <c>SendAttempt</c> (int, not null, default 0),
    /// <c>SendingStartedAt</c> and <c>SendLeaseUntil</c> (datetime2(3), null) and <c>BodyHash</c> (binary(32), null: SHA-256 of the body,
    /// set at claim). The new <c>DeliveryStatus</c> value <c>Sending</c> needs no schema change (nvarchar(32), no CHECK). No grant change.
    /// </summary>
    public partial class CrmTwoPhaseSend : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "BodyHash",
                schema: "crm",
                table: "Message",
                type: "binary(32)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SendAttempt",
                schema: "crm",
                table: "Message",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendLeaseUntil",
                schema: "crm",
                table: "Message",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendingStartedAt",
                schema: "crm",
                table: "Message",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BodyHash",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "SendAttempt",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "SendLeaseUntil",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "SendingStartedAt",
                schema: "crm",
                table: "Message");
        }
    }
}
