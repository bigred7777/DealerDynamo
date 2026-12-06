using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 12 (user decisions U4/U5, ruling R35).
    /// <list type="bullet">
    /// <item><c>crm.PossibleRevocation</c>: Tier 3 possible-revocation flags (composite tenant FKs to Customer and Message); at most one
    /// <c>Open</c> per (tenant, channel, point) through the filtered unique index <c>UX_PossibleRevocation_Open_Point</c>. Manifest
    /// <c>ReadWrite</c> (resolved, never deleted).</item>
    /// <item><c>crm.InboundFailure</c>: signed, routed inbound SMS/crm email that failed deterministically (raw capped at 1 MiB,
    /// CHECK). Manifest <c>ReadInsert</c> (append-only).</item>
    /// <item><c>UX_Conversation_Customer_Channel_Rooftop</c>: one live conversation per (tenant, customer, channel, rooftop), so
    /// concurrent first messages share it. No release exists yet, so there is no production data to merge first; a database with
    /// duplicates from Task 11's unconstrained get-or-create (only possible under a race) fails here loudly rather than silently.</item>
    /// <item><c>crm.ContactConsent.CustomerId</c> becomes nullable: an unknown or shared number's STOP still opts the number out (consent
    /// belongs to the contact point). The FK stays.</item>
    /// </list>
    /// </summary>
    public partial class CrmInboundRevocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "CustomerId",
                schema: "crm",
                table: "ContactConsent",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.CreateTable(
                name: "InboundFailure",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Raw = table.Column<string>(type: "nvarchar(max)", nullable: false),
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
                    table.PrimaryKey("PK_InboundFailure", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_InboundFailure_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_InboundFailure_Raw_Length", "LEN([Raw]) <= 1048576");
                });

            migrationBuilder.CreateTable(
                name: "PossibleRevocation",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContactPoint = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ResolvedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    DismissReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PossibleRevocation", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_PossibleRevocation_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PossibleRevocation_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PossibleRevocation_Message_TenantId_MessageId",
                        columns: x => new { x.TenantId, x.MessageId },
                        principalSchema: "crm",
                        principalTable: "Message",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_Conversation_Customer_Channel_Rooftop",
                schema: "crm",
                table: "Conversation",
                columns: new[] { "TenantId", "CustomerId", "Channel", "RooftopId" },
                unique: true,
                filter: "[IsDeleted] = 0 AND [RooftopId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_InboundFailure_TenantId_ReceivedAt",
                schema: "crm",
                table: "InboundFailure",
                columns: new[] { "TenantId", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PossibleRevocation_TenantId_CustomerId",
                schema: "crm",
                table: "PossibleRevocation",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_PossibleRevocation_TenantId_MessageId",
                schema: "crm",
                table: "PossibleRevocation",
                columns: new[] { "TenantId", "MessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_PossibleRevocation_TenantId_Status_DetectedAt",
                schema: "crm",
                table: "PossibleRevocation",
                columns: new[] { "TenantId", "Status", "DetectedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_PossibleRevocation_Open_Point",
                schema: "crm",
                table: "PossibleRevocation",
                columns: new[] { "TenantId", "Channel", "ContactPoint" },
                unique: true,
                filter: "[Status] = N'Open'");

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'PossibleRevocation', N'ReadWrite'), (N'crm', N'InboundFailure', N'ReadInsert');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest rows and the policy predicates go before the tables (policies are schema-bound).
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName IN (N'PossibleRevocation', N'InboundFailure');");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'InboundFailure';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'PossibleRevocation';");

            migrationBuilder.DropTable(
                name: "InboundFailure",
                schema: "crm");

            migrationBuilder.DropTable(
                name: "PossibleRevocation",
                schema: "crm");

            migrationBuilder.DropIndex(
                name: "UX_Conversation_Customer_Channel_Rooftop",
                schema: "crm",
                table: "Conversation");

            // Local development only (deploys roll forward): fails, rather than inventing a customer, if customer-less consent rows exist.
            migrationBuilder.AlterColumn<Guid>(
                name: "CustomerId",
                schema: "crm",
                table: "ContactConsent",
                type: "uniqueidentifier",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
