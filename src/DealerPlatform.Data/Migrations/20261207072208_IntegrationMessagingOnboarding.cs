using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 10: the messaging onboarding state machine (spec 7.7). New tables, under RLS with composite tenant FKs:
    /// <list type="bullet">
    /// <item><c>integration.MessagingOnboarding</c> (IAudited; manifest ReadWriteDelete: provisioning runs in the app, and reverting a rooftop
    /// brand unit deletes its rows): one row per written step
    /// of one unit (track, rooftop-or-group, step); a missing row is NotStarted. Unique per (tenant, track, rooftop, step), unfiltered so the
    /// group's NULL rooftop counts as one value.</item>
    /// <item><c>integration.MessagingBusinessProfile</c> (IAudited; manifest ReadWriteDelete, for the same revert): a brand unit's 10DLC business profile, 1:1 with its
    /// <c>business-profile</c> step row. The EIN and contact are one ciphertext (purpose <c>integration.MessagingOnboarding.BusinessProfile</c>,
    /// AAD row id = the step row's id), read only through the CRM's OnboardingService, which audits <c>Read:BusinessProfile</c>.</item>
    /// </list>
    /// </summary>
    public partial class IntegrationMessagingOnboarding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MessagingOnboarding",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Track = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Step = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ProviderRef = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    UpdatedByName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingOnboarding", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_MessagingOnboarding_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_MessagingOnboarding_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MessagingBusinessProfile",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OnboardingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LegalName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Street = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    City = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    State = table.Column<string>(type: "char(2)", nullable: false),
                    PostalCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Website = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PiiEncrypted = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    EncryptionKeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingBusinessProfile", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_MessagingBusinessProfile_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_MessagingBusinessProfile_State", "[State] LIKE '[A-Z][A-Z]'");
                    table.ForeignKey(
                        name: "FK_MessagingBusinessProfile_MessagingOnboarding_TenantId_OnboardingId",
                        columns: x => new { x.TenantId, x.OnboardingId },
                        principalSchema: "integration",
                        principalTable: "MessagingOnboarding",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_MessagingBusinessProfile_Onboarding",
                schema: "integration",
                table: "MessagingBusinessProfile",
                columns: new[] { "TenantId", "OnboardingId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingOnboarding_TenantId_RooftopId",
                schema: "integration",
                table: "MessagingOnboarding",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_MessagingOnboarding_Step",
                schema: "integration",
                table: "MessagingOnboarding",
                columns: new[] { "TenantId", "Track", "RooftopId", "Step" },
                unique: true);

            migrationBuilder.Sql("""
                INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
                    (N'integration', N'MessagingOnboarding', N'ReadWriteDelete'),
                    (N'integration', N'MessagingBusinessProfile', N'ReadWriteDelete');
                """);
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'integration' AND TableName IN (N'MessagingOnboarding', N'MessagingBusinessProfile');");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'MessagingBusinessProfile';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'integration', N'MessagingOnboarding';");

            migrationBuilder.DropTable(
                name: "MessagingBusinessProfile",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "MessagingOnboarding",
                schema: "integration");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
