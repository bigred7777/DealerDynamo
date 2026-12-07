using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 8 (U-P4-7, spec 7.7 and 7.9): who captured a consent, and the narrow third-party override's records.
    /// <list type="bullet">
    /// <item><c>crm.ContactConsent.CapturedBy</c> (Dealer | ThirdPartyLead), NOT NULL with no default in the end (every writer sets it). Existing
    /// rows start as <c>Dealer</c> from a temporary named default, then <see cref="BackfillSql"/> marks lead-intake consent
    /// <c>ThirdPartyLead</c>. The backfill runs with the crm tenant policy switched off inside the migration's transaction (RLS applies to
    /// the migrator's login too, and no tenant is in SESSION_CONTEXT); the policy's schema lock keeps other sessions out until commit.</item>
    /// <item><c>crm.Message.ConsentCapturedBy</c> (ruling R12: set at claim for Automated/Marketing SMS) and <c>crm.Message.ProviderFailureCode</c>
    /// (the provider's failure code slug, for the kill switch's complaint count). Nullable; existing rows stay null.</item>
    /// <item><c>crm.ConsentEvidence</c>: write-once proof per consent (manifest ReadInsert), CHECK that an IP address or a certificate
    /// reference is present, composite tenant FKs to the consent and the lead source.</item>
    /// <item><c>crm.ThirdPartyConsentSource</c>: the operator allowlist (manifest ReadOnly for dp_app; INSERT and DELETE granted directly to
    /// dp_platform, the ops endpoints' login, as <c>PlatformEntitlements</c> did for entitlements).</item>
    /// <item>Role <c>dp_killswitch</c> (fix round 1, I1): the Workers' third-party consent kill switch login (<c>ConnectionStrings:KillSwitch</c>),
    /// single-purpose like dp_scheduler. A member of dp_app (it pauses enrollments and writes the alert, outbox and audit rows as the tenant)
    /// plus exactly one direct grant: UPDATE of <c>platform.TenantEntitlement</c> (<c>EffectiveTo</c>, <c>UpdatedAt</c>, <c>UpdatedBy</c>),
    /// the columns <c>EntitlementService.EndAsync</c> writes. No INSERT, no DELETE, no other column; dp_app's SELECT covers the reads.</item>
    /// </list>
    /// </summary>
    public partial class CrmConsentCapturedBy : Migration
    {
        /// <summary>
        /// The deterministic backfill (also run by the tests, limited to one tenant): an OptIn row becomes <c>ThirdPartyLead</c> when lead
        /// intake wrote it (<c>Source</c> <c>lead:{source name}</c>, as <c>LeadProcessor</c> writes it) and it is not provably the dealer's own:
        /// a website form (<c>EvidenceRef</c> <c>form:{id}</c>) or a lead whose raw payload (<c>EvidenceRef</c> <c>lead-raw:{id}</c>) was
        /// entered by staff or arrived on the dealer's own channels (<c>Format</c> <c>manual</c>, <c>form</c> or <c>sms</c>). Everything
        /// else (staff, keyword, unsubscribe and revocation rows, every opt-out) stays <c>Dealer</c>. A lead-intake row whose raw payload
        /// cannot be found is <c>ThirdPartyLead</c>, the conservative choice. Running it twice changes nothing. With
        /// <paramref name="tenantId"/>, only that tenant's rows.
        /// </summary>
        public static string BackfillSql(Guid? tenantId = null) => $"""
            UPDATE c SET CapturedBy = N'ThirdPartyLead'
            FROM crm.ContactConsent c
            WHERE c.Status = N'OptIn' AND c.CapturedBy <> N'ThirdPartyLead'
              AND c.Source LIKE N'lead:%'
              AND (c.EvidenceRef IS NULL OR c.EvidenceRef NOT LIKE N'form:%')
              AND NOT EXISTS (
                  SELECT 1 FROM crm.LeadRawPayload r
                  WHERE r.TenantId = c.TenantId AND c.EvidenceRef LIKE N'lead-raw:%'
                    AND r.Id = TRY_CONVERT(uniqueidentifier, SUBSTRING(c.EvidenceRef, 10, 36))
                    AND r.Format IN (N'manual', N'form', N'sms'))
              {(tenantId is { } t ? $"AND c.TenantId = '{t:D}'" : "")};
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConsentCapturedBy",
                schema: "crm",
                table: "Message",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderFailureCode",
                schema: "crm",
                table: "Message",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            // Existing rows start as Dealer from a temporary named default, dropped at once: the model has no default, every writer sets it.
            migrationBuilder.Sql("ALTER TABLE crm.ContactConsent ADD CapturedBy nvarchar(32) NOT NULL CONSTRAINT DF_ContactConsent_CapturedBy_Backfill DEFAULT (N'Dealer');");
            migrationBuilder.Sql("ALTER TABLE crm.ContactConsent DROP CONSTRAINT DF_ContactConsent_CapturedBy_Backfill;");
            migrationBuilder.Sql("ALTER SECURITY POLICY security.TenantPolicy_crm WITH (STATE = OFF);");
            migrationBuilder.Sql(BackfillSql());
            migrationBuilder.Sql("ALTER SECURITY POLICY security.TenantPolicy_crm WITH (STATE = ON);");

            migrationBuilder.CreateTable(
                name: "ConsentEvidence",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConsentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DisclosureText = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CapturedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    IpAddress = table.Column<string>(type: "nvarchar(45)", maxLength: 45, nullable: true),
                    CertificateRef = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    LeadSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsentEvidence", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ConsentEvidence_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_ConsentEvidence_Proof", "[IpAddress] IS NOT NULL OR [CertificateRef] IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_ConsentEvidence_ContactConsent_TenantId_ConsentId",
                        columns: x => new { x.TenantId, x.ConsentId },
                        principalSchema: "crm",
                        principalTable: "ContactConsent",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ConsentEvidence_LeadSource_TenantId_LeadSourceId",
                        columns: x => new { x.TenantId, x.LeadSourceId },
                        principalSchema: "crm",
                        principalTable: "LeadSource",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ThirdPartyConsentSource",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LeadSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ApprovedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ThirdPartyConsentSource", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ThirdPartyConsentSource_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ThirdPartyConsentSource_LeadSource_TenantId_LeadSourceId",
                        columns: x => new { x.TenantId, x.LeadSourceId },
                        principalSchema: "crm",
                        principalTable: "LeadSource",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConsentEvidence_TenantId_LeadSourceId",
                schema: "crm",
                table: "ConsentEvidence",
                columns: new[] { "TenantId", "LeadSourceId" });

            migrationBuilder.CreateIndex(
                name: "UX_ConsentEvidence_Consent",
                schema: "crm",
                table: "ConsentEvidence",
                columns: new[] { "TenantId", "ConsentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_ThirdPartyConsentSource_Source",
                schema: "crm",
                table: "ThirdPartyConsentSource",
                columns: new[] { "TenantId", "LeadSourceId" },
                unique: true);

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'ConsentEvidence', N'ReadInsert'), (N'crm', N'ThirdPartyConsentSource', N'ReadOnly');");
            migrationBuilder.Sql("GRANT INSERT, DELETE ON OBJECT::crm.ThirdPartyConsentSource TO dp_platform;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_killswitch') IS NULL CREATE ROLE dp_killswitch AUTHORIZATION dbo;");
            migrationBuilder.Sql("ALTER ROLE dp_app ADD MEMBER dp_killswitch;");
            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.TenantEntitlement ([EffectiveTo], [UpdatedAt], [UpdatedBy]) TO dp_killswitch;");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE INSERT, DELETE ON OBJECT::crm.ThirdPartyConsentSource FROM dp_platform;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_killswitch') IS NOT NULL REVOKE UPDATE ON OBJECT::platform.TenantEntitlement ([EffectiveTo], [UpdatedAt], [UpdatedBy]) FROM dp_killswitch;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_killswitch') IS NOT NULL ALTER ROLE dp_app DROP MEMBER dp_killswitch;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_killswitch') IS NOT NULL DROP ROLE dp_killswitch;");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName IN (N'ConsentEvidence', N'ThirdPartyConsentSource');");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'ConsentEvidence';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'ThirdPartyConsentSource';");

            migrationBuilder.DropTable(
                name: "ConsentEvidence",
                schema: "crm");

            migrationBuilder.DropTable(
                name: "ThirdPartyConsentSource",
                schema: "crm");

            migrationBuilder.DropColumn(
                name: "ConsentCapturedBy",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "ProviderFailureCode",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "CapturedBy",
                schema: "crm",
                table: "ContactConsent");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
