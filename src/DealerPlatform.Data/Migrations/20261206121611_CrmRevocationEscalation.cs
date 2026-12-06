using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 12 fix round 1 (U6, R36 M2). <c>crm.PossibleRevocation.Trigger</c> (Phrase | Word | WrongNumber | WhoIsThis; existing
    /// rows default to <c>Phrase</c>, the behaviour they were created with) and <c>EscalatedAt</c>. New <c>crm.SystemSmsRequest</c> (the HELP
    /// reply's recipient, so no phone number travels in an event payload), unique per (tenant, inbound provider message id), manifest
    /// <c>ReadWrite</c> (the consumer sets <c>SentAt</c>; never deleted).
    /// </summary>
    public partial class CrmRevocationEscalation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "EscalatedAt",
                schema: "crm",
                table: "PossibleRevocation",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Trigger",
                schema: "crm",
                table: "PossibleRevocation",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Phrase");

            migrationBuilder.CreateTable(
                name: "SystemSmsRequest",
                schema: "crm",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    To = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ProviderMessageId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SentAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SystemSmsRequest", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_SystemSmsRequest_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_SystemSmsRequest_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SystemSmsRequest_TenantId_RooftopId",
                schema: "crm",
                table: "SystemSmsRequest",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "UX_SystemSmsRequest_Tenant_ProviderMessageId",
                schema: "crm",
                table: "SystemSmsRequest",
                columns: new[] { "TenantId", "ProviderMessageId" },
                unique: true);

            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'crm', N'SystemSmsRequest', N'ReadWrite');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'SystemSmsRequest';");
            migrationBuilder.Sql("EXEC security.usp_RemoveTableFromPolicies N'crm', N'SystemSmsRequest';");

            migrationBuilder.DropTable(
                name: "SystemSmsRequest",
                schema: "crm");

            migrationBuilder.DropColumn(
                name: "EscalatedAt",
                schema: "crm",
                table: "PossibleRevocation");

            migrationBuilder.DropColumn(
                name: "Trigger",
                schema: "crm",
                table: "PossibleRevocation");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
