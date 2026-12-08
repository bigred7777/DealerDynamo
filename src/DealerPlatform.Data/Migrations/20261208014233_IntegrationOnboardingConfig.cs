using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 14: <c>integration.MessagingOnboarding.ConfigJson</c> (nullable nvarchar(max), CHECK ISJSON), where the <c>SmsBrand/campaign</c>
    /// step keeps <c>throughputPerMinute</c> (campaign pacing). Existing rows stay null (the 60/min default). No manifest change: the table's
    /// ReadWriteDelete grant covers the new column, so Down only drops what Up added.
    /// </summary>
    public partial class IntegrationOnboardingConfig : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigJson",
                schema: "integration",
                table: "MessagingOnboarding",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_MessagingOnboarding_ConfigJson",
                schema: "integration",
                table: "MessagingOnboarding",
                sql: "ISJSON([ConfigJson]) = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_MessagingOnboarding_ConfigJson",
                schema: "integration",
                table: "MessagingOnboarding");

            migrationBuilder.DropColumn(
                name: "ConfigJson",
                schema: "integration",
                table: "MessagingOnboarding");
        }
    }
}
