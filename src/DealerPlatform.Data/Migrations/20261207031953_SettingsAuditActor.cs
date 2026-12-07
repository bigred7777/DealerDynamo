using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 3: the audit trail records the actor tier and a reason (spec 7.5). Purely additive: <c>platform.AuditLog</c> gains
    /// <c>ActorTier</c> (nvarchar(16), null) and <c>Reason</c> (nvarchar(500), null), stamped from <c>PlatformDbContext.AuditActor</c>;
    /// existing rows and writers that set no actor leave both null. No grant change (AuditLog is already ReadInsert for dp_app).
    /// </summary>
    public partial class SettingsAuditActor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActorTier",
                schema: "platform",
                table: "AuditLog",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                schema: "platform",
                table: "AuditLog",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActorTier",
                schema: "platform",
                table: "AuditLog");

            migrationBuilder.DropColumn(
                name: "Reason",
                schema: "platform",
                table: "AuditLog");
        }
    }
}
