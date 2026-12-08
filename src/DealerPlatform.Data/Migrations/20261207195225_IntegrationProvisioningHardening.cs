using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 12 (Twilio provisioning).
    /// <list type="bullet">
    /// <item><c>integration.MessagingBusinessProfile</c>: the business address leaves its plain columns (<c>Street</c>, <c>City</c>, <c>State</c>,
    /// <c>PostalCode</c>, and the State CHECK) and joins the EIN and contact in the encrypted <c>PiiEncrypted</c> document (ruling: profile PII is
    /// never stored in plain columns). Plan 4 is not deployed, so no stored profile has to be carried over; a profile written before this
    /// migration must be stored again.</item>
    /// <item><c>integration.ProviderConnectionSecret</c>: <c>UX_ProviderConnectionSecret_Current</c>, at most one current (RetiredAt NULL) secret
    /// version per connection.</item>
    /// </list>
    /// </summary>
    public partial class IntegrationProvisioningHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Fix round 1 (M1): dropping the plain address columns would lose any stored address, so refuse on a database that has profiles.
            // Counted from sys.partitions: row-level security hides every row from a session without a tenant, so COUNT(*) would read 0.
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM sys.partitions
                           WHERE object_id = OBJECT_ID(N'integration.MessagingBusinessProfile') AND index_id IN (0, 1) AND rows > 0)
                    THROW 50090, N'IntegrationProvisioningHardening: integration.MessagingBusinessProfile has rows; their plain address would be lost. Move them first.', 1;
                """);
            migrationBuilder.DropCheckConstraint(
                name: "CK_MessagingBusinessProfile_State",
                schema: "integration",
                table: "MessagingBusinessProfile");

            migrationBuilder.DropColumn(
                name: "City",
                schema: "integration",
                table: "MessagingBusinessProfile");

            migrationBuilder.DropColumn(
                name: "PostalCode",
                schema: "integration",
                table: "MessagingBusinessProfile");

            migrationBuilder.DropColumn(
                name: "State",
                schema: "integration",
                table: "MessagingBusinessProfile");

            migrationBuilder.DropColumn(
                name: "Street",
                schema: "integration",
                table: "MessagingBusinessProfile");

            migrationBuilder.CreateIndex(
                name: "UX_ProviderConnectionSecret_Current",
                schema: "integration",
                table: "ProviderConnectionSecret",
                columns: new[] { "TenantId", "ConnectionId" },
                unique: true,
                filter: "[RetiredAt] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_ProviderConnectionSecret_Current",
                schema: "integration",
                table: "ProviderConnectionSecret");

            migrationBuilder.AddColumn<string>(
                name: "City",
                schema: "integration",
                table: "MessagingBusinessProfile",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "PostalCode",
                schema: "integration",
                table: "MessagingBusinessProfile",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "State",
                schema: "integration",
                table: "MessagingBusinessProfile",
                type: "char(2)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Street",
                schema: "integration",
                table: "MessagingBusinessProfile",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            // Development only (deploys are roll-forward): rows stored since Up have no plain address, so the CHECK is added without checking them.
            migrationBuilder.Sql(
                "ALTER TABLE integration.MessagingBusinessProfile WITH NOCHECK ADD CONSTRAINT CK_MessagingBusinessProfile_State CHECK ([State] LIKE '[A-Z][A-Z]');");
        }
    }
}
