using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// User decision 5 (spec 7.4): <c>crm.CustomerEmail.UndeliverableAt</c> (nullable datetime2(3)) and <c>UndeliverableReason</c> (nullable
    /// nvarchar(64), a reason code only), set by a SendGrid hard bounce and cleared by an address change, staff, or a dealer Written email
    /// opt-in. Additive and roll-forward: existing rows stay null (deliverable). No manifest change: crm.CustomerEmail's table grant
    /// (ReadWriteDelete, migration Crm) covers the new columns, and there is no ColumnDeny row for the table.
    /// </summary>
    public partial class CrmCustomerEmailUndeliverable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "UndeliverableAt",
                schema: "crm",
                table: "CustomerEmail",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UndeliverableReason",
                schema: "crm",
                table: "CustomerEmail",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UndeliverableAt",
                schema: "crm",
                table: "CustomerEmail");

            migrationBuilder.DropColumn(
                name: "UndeliverableReason",
                schema: "crm",
                table: "CustomerEmail");
        }
    }
}
