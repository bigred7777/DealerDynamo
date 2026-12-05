using System;
using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class SalesFi : Migration
    {
        private static readonly (string Schema, string Table)[] Tables =
        [
            ("fi", "ComplianceCheck"), ("fi", "CreditApplication"), ("fi", "CreditReport"), ("fi", "Lender"),
            ("fi", "LenderProgram"), ("fi", "LenderSubmission"), ("fi", "Menu"), ("fi", "MenuPresentation"),
            ("fi", "Product"), ("fi", "ProductRate"),
            ("sales", "Deal"), ("sales", "DealBuyer"), ("sales", "DealChecklist"), ("sales", "DealCommission"),
            ("sales", "DealDocument"), ("sales", "DealFee"), ("sales", "DealFinancing"), ("sales", "DealGross"),
            ("sales", "DealHistory"), ("sales", "DealProduct"), ("sales", "DealProposal"), ("sales", "DealSalesperson"),
            ("sales", "DealTax"), ("sales", "DealTrade"), ("sales", "DealVehicle"), ("sales", "FeeSchedule"),
            ("sales", "TaxJurisdiction"), ("sales", "TaxRule")
        ];

        /// <summary>
        /// Tax reference data and the system-versioned history table are read-only to the app; compliance checks and
        /// credit reports are records that are only ever added; everything else is ReadWrite (no deletes on financial tables).
        /// </summary>
        private static string AccessFor(string table) => table switch
        {
            "TaxJurisdiction" or "TaxRule" or "DealHistory" => "ReadOnly",
            "ComplianceCheck" or "CreditReport" => "ReadInsert",
            _ => "ReadWrite"
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "fi");

            migrationBuilder.EnsureSchema(
                name: "sales");

            migrationBuilder.CreateTable(
                name: "Deal",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SalesManagerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FiManagerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LockedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ContractedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    DeliveredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    FundedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    BookedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    UnwoundAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "datetime2", nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodEndColumn", true),
                    PeriodStart = table.Column<DateTime>(type: "datetime2", nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodStartColumn", true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deal", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Deal_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_Deal_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Deal_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Deal_User_TenantId_FiManagerId",
                        columns: x => new { x.TenantId, x.FiManagerId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Deal_User_TenantId_SalesManagerId",
                        columns: x => new { x.TenantId, x.SalesManagerId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "DealHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "sales")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.CreateTable(
                name: "FeeSchedule",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StateCode = table.Column<string>(type: "char(2)", nullable: false),
                    DealType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    FeeType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    IsTaxable = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FeeSchedule", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_FeeSchedule_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_FeeSchedule_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Lender",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ContactName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ContactEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    ContactPhone = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    FundingAddress = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ReserveCap = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Lender", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Lender_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "Menu",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Menu", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Menu_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_Menu_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Menu_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Product",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ProviderName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Product", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Product_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "TaxJurisdiction",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Level = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaxJurisdiction", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceCheck",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CheckType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Result = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    Details = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceCheck", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ComplianceCheck_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ComplianceCheck_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceCheck_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CreditApplication",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IncomeEncrypted = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    EmployerEncrypted = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    ResidenceEncrypted = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    EncryptionKeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ConsentAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditApplication", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_CreditApplication_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_CreditApplication_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CreditApplication_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CreditReport",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Bureau = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Score = table.Column<int>(type: "int", nullable: true),
                    PulledAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    PermissiblePurpose = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ReportEncrypted = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    EncryptionKeyId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    RedFlagsResult = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditReport", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_CreditReport_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_CreditReport_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CreditReport_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealBuyer",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealBuyer", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealBuyer_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealBuyer_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealBuyer_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealChecklist",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Item = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    IsComplete = table.Column<bool>(type: "bit", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealChecklist", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealChecklist_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealChecklist_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealCommission",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    CalculatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealCommission", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealCommission_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealCommission_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealCommission_User_TenantId_UserId",
                        columns: x => new { x.TenantId, x.UserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealDocument",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    SignStatus = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    GeneratedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    SignedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealDocument", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealDocument_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealDocument_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealFee",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FeeType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    IsTaxable = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealFee", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealFee_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealFee_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealGross",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FrontGross = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    BackGross = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    TotalGross = table.Column<decimal>(type: "decimal(19,4)", nullable: false, computedColumnSql: "[FrontGross] + [BackGross]", stored: true),
                    CalculatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealGross", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealGross_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealGross_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealProposal",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    SellingPrice = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    DownPayment = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    TermMonths = table.Column<int>(type: "int", nullable: false),
                    Rate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: true),
                    MoneyFactor = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: true),
                    Residual = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    Payment = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    PresentedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealProposal", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealProposal_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealProposal_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealSalesperson",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SplitPercent = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealSalesperson", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealSalesperson_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_DealSalesperson_SplitPercent", "[SplitPercent] >= 0 AND [SplitPercent] <= 1");
                    table.ForeignKey(
                        name: "FK_DealSalesperson_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealSalesperson_User_TenantId_UserId",
                        columns: x => new { x.TenantId, x.UserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealTrade",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AppraisalId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Allowance = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Acv = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Payoff = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    PayoffLender = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    LienHolder = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    NewStockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealTrade", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealTrade_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealTrade_Appraisal_TenantId_AppraisalId",
                        columns: x => new { x.TenantId, x.AppraisalId },
                        principalSchema: "inventory",
                        principalTable: "Appraisal",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealTrade_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealTrade_StockUnit_TenantId_RooftopId_NewStockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.NewStockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealTrade_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealVehicle",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellingPrice = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Discount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    RebatesApplied = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealVehicle", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealVehicle_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealVehicle_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealVehicle_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealFinancing",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LenderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TermMonths = table.Column<int>(type: "int", nullable: false),
                    Apr = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    BuyRate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    SellRate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    AmountFinanced = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Payment = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    FirstPaymentDate = table.Column<DateOnly>(type: "date", nullable: true),
                    LeaseResidual = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    MoneyFactor = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: true),
                    MilesPerYear = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealFinancing", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealFinancing_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealFinancing_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealFinancing_Lender_TenantId_LenderId",
                        columns: x => new { x.TenantId, x.LenderId },
                        principalSchema: "fi",
                        principalTable: "Lender",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LenderProgram",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LenderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CreditTier = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    IsLease = table.Column<bool>(type: "bit", nullable: false),
                    MinTermMonths = table.Column<int>(type: "int", nullable: false),
                    MaxTermMonths = table.Column<int>(type: "int", nullable: false),
                    BaseRate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    MaxAdvancePercent = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    ResidualPercent = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LenderProgram", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LenderProgram_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_LenderProgram_Lender_TenantId_LenderId",
                        columns: x => new { x.TenantId, x.LenderId },
                        principalSchema: "fi",
                        principalTable: "Lender",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LenderSubmission",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LenderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    StipulationsJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ExternalReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LenderSubmission", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LenderSubmission_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_LenderSubmission_StipulationsJson", "ISJSON([StipulationsJson]) = 1");
                    table.ForeignKey(
                        name: "FK_LenderSubmission_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LenderSubmission_Lender_TenantId_LenderId",
                        columns: x => new { x.TenantId, x.LenderId },
                        principalSchema: "fi",
                        principalTable: "Lender",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MenuPresentation",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MenuId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PresentedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    OfferedJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SelectedJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    DeclinedJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CustomerAcknowledgedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MenuPresentation", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_MenuPresentation_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_MenuPresentation_DeclinedJson", "ISJSON([DeclinedJson]) = 1");
                    table.CheckConstraint("CK_MenuPresentation_OfferedJson", "ISJSON([OfferedJson]) = 1");
                    table.CheckConstraint("CK_MenuPresentation_SelectedJson", "ISJSON([SelectedJson]) = 1");
                    table.ForeignKey(
                        name: "FK_MenuPresentation_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MenuPresentation_Menu_TenantId_RooftopId_MenuId",
                        columns: x => new { x.TenantId, x.RooftopId, x.MenuId },
                        principalSchema: "fi",
                        principalTable: "Menu",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealProduct",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Price = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    TermMonths = table.Column<int>(type: "int", nullable: true),
                    ProviderContractNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealProduct", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealProduct_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealProduct_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealProduct_Product_TenantId_ProductId",
                        columns: x => new { x.TenantId, x.ProductId },
                        principalSchema: "fi",
                        principalTable: "Product",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProductRate",
                schema: "fi",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TermMonths = table.Column<int>(type: "int", nullable: true),
                    MileageLimit = table.Column<int>(type: "int", nullable: true),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    SuggestedRetail = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductRate", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ProductRate_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ProductRate_Product_TenantId_ProductId",
                        columns: x => new { x.TenantId, x.ProductId },
                        principalSchema: "fi",
                        principalTable: "Product",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DealTax",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TaxJurisdictionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Rate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    TaxableBase = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DealTax", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DealTax_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DealTax_Deal_TenantId_RooftopId_DealId",
                        columns: x => new { x.TenantId, x.RooftopId, x.DealId },
                        principalSchema: "sales",
                        principalTable: "Deal",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DealTax_TaxJurisdiction_TaxJurisdictionId",
                        column: x => x.TaxJurisdictionId,
                        principalSchema: "sales",
                        principalTable: "TaxJurisdiction",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaxRule",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TaxJurisdictionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DealType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Rate = table.Column<decimal>(type: "decimal(9,6)", precision: 9, scale: 6, nullable: false),
                    TaxesFees = table.Column<bool>(type: "bit", nullable: false),
                    TradeInReducesBase = table.Column<bool>(type: "bit", nullable: false),
                    EffectiveFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    EffectiveTo = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaxRule", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaxRule_TaxJurisdiction_TaxJurisdictionId",
                        column: x => x.TaxJurisdictionId,
                        principalSchema: "sales",
                        principalTable: "TaxJurisdiction",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Opportunity_TenantId_RooftopId_DealId",
                schema: "crm",
                table: "Opportunity",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCheck_TenantId_CustomerId",
                schema: "fi",
                table: "ComplianceCheck",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCheck_TenantId_RooftopId_DealId",
                schema: "fi",
                table: "ComplianceCheck",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditApplication_TenantId_CustomerId",
                schema: "fi",
                table: "CreditApplication",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditApplication_TenantId_RooftopId_DealId",
                schema: "fi",
                table: "CreditApplication",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditReport_TenantId_CustomerId",
                schema: "fi",
                table: "CreditReport",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditReport_TenantId_RooftopId_DealId",
                schema: "fi",
                table: "CreditReport",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_Deal_TenantId_FiManagerId",
                schema: "sales",
                table: "Deal",
                columns: new[] { "TenantId", "FiManagerId" });

            migrationBuilder.CreateIndex(
                name: "IX_Deal_TenantId_RooftopId",
                schema: "sales",
                table: "Deal",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_Deal_TenantId_RooftopId_DealNumber",
                schema: "sales",
                table: "Deal",
                columns: new[] { "TenantId", "RooftopId", "DealNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deal_TenantId_RooftopId_Status",
                schema: "sales",
                table: "Deal",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Deal_TenantId_SalesManagerId",
                schema: "sales",
                table: "Deal",
                columns: new[] { "TenantId", "SalesManagerId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealBuyer_TenantId_CustomerId",
                schema: "sales",
                table: "DealBuyer",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealBuyer_TenantId_RooftopId_DealId_CustomerId",
                schema: "sales",
                table: "DealBuyer",
                columns: new[] { "TenantId", "RooftopId", "DealId", "CustomerId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealChecklist_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealChecklist",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealCommission_TenantId_RooftopId_DealId_UserId_Role",
                schema: "sales",
                table: "DealCommission",
                columns: new[] { "TenantId", "RooftopId", "DealId", "UserId", "Role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealCommission_TenantId_UserId",
                schema: "sales",
                table: "DealCommission",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealDocument_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealDocument",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealFee_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealFee",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealFinancing_TenantId_DealId",
                schema: "sales",
                table: "DealFinancing",
                columns: new[] { "TenantId", "DealId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealFinancing_TenantId_LenderId",
                schema: "sales",
                table: "DealFinancing",
                columns: new[] { "TenantId", "LenderId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealFinancing_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealFinancing",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealGross_TenantId_DealId",
                schema: "sales",
                table: "DealGross",
                columns: new[] { "TenantId", "DealId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealGross_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealGross",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealProduct_TenantId_ProductId",
                schema: "sales",
                table: "DealProduct",
                columns: new[] { "TenantId", "ProductId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealProduct_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealProduct",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealProposal_TenantId_RooftopId_DealId_Version",
                schema: "sales",
                table: "DealProposal",
                columns: new[] { "TenantId", "RooftopId", "DealId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealSalesperson_TenantId_RooftopId_DealId_UserId",
                schema: "sales",
                table: "DealSalesperson",
                columns: new[] { "TenantId", "RooftopId", "DealId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealSalesperson_TenantId_UserId",
                schema: "sales",
                table: "DealSalesperson",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealTax_TaxJurisdictionId",
                schema: "sales",
                table: "DealTax",
                column: "TaxJurisdictionId");

            migrationBuilder.CreateIndex(
                name: "IX_DealTax_TenantId_RooftopId_DealId_TaxJurisdictionId",
                schema: "sales",
                table: "DealTax",
                columns: new[] { "TenantId", "RooftopId", "DealId", "TaxJurisdictionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealTrade_TenantId_AppraisalId",
                schema: "sales",
                table: "DealTrade",
                columns: new[] { "TenantId", "AppraisalId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealTrade_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealTrade",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealTrade_TenantId_RooftopId_NewStockUnitId",
                schema: "sales",
                table: "DealTrade",
                columns: new[] { "TenantId", "RooftopId", "NewStockUnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealTrade_TenantId_VehicleId",
                schema: "sales",
                table: "DealTrade",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealVehicle_TenantId_DealId",
                schema: "sales",
                table: "DealVehicle",
                columns: new[] { "TenantId", "DealId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DealVehicle_TenantId_RooftopId_DealId",
                schema: "sales",
                table: "DealVehicle",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_DealVehicle_TenantId_RooftopId_StockUnitId",
                schema: "sales",
                table: "DealVehicle",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_FeeSchedule_TenantId_RooftopId",
                schema: "sales",
                table: "FeeSchedule",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_FeeSchedule_TenantId_RooftopId_StateCode",
                schema: "sales",
                table: "FeeSchedule",
                columns: new[] { "TenantId", "RooftopId", "StateCode" });

            migrationBuilder.CreateIndex(
                name: "IX_Lender_TenantId_Name",
                schema: "fi",
                table: "Lender",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LenderProgram_TenantId_LenderId",
                schema: "fi",
                table: "LenderProgram",
                columns: new[] { "TenantId", "LenderId" });

            migrationBuilder.CreateIndex(
                name: "IX_LenderSubmission_TenantId_LenderId",
                schema: "fi",
                table: "LenderSubmission",
                columns: new[] { "TenantId", "LenderId" });

            migrationBuilder.CreateIndex(
                name: "IX_LenderSubmission_TenantId_RooftopId_DealId",
                schema: "fi",
                table: "LenderSubmission",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_Menu_TenantId_RooftopId",
                schema: "fi",
                table: "Menu",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_Menu_TenantId_RooftopId_Name",
                schema: "fi",
                table: "Menu",
                columns: new[] { "TenantId", "RooftopId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MenuPresentation_TenantId_RooftopId_DealId",
                schema: "fi",
                table: "MenuPresentation",
                columns: new[] { "TenantId", "RooftopId", "DealId" });

            migrationBuilder.CreateIndex(
                name: "IX_MenuPresentation_TenantId_RooftopId_MenuId",
                schema: "fi",
                table: "MenuPresentation",
                columns: new[] { "TenantId", "RooftopId", "MenuId" });

            migrationBuilder.CreateIndex(
                name: "IX_Product_TenantId_Name",
                schema: "fi",
                table: "Product",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProductRate_TenantId_ProductId",
                schema: "fi",
                table: "ProductRate",
                columns: new[] { "TenantId", "ProductId" });

            migrationBuilder.CreateIndex(
                name: "IX_TaxJurisdiction_Level_Code",
                schema: "sales",
                table: "TaxJurisdiction",
                columns: new[] { "Level", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaxRule_TaxJurisdictionId_EffectiveFrom",
                schema: "sales",
                table: "TaxRule",
                columns: new[] { "TaxJurisdictionId", "EffectiveFrom" });

            migrationBuilder.AddForeignKey(
                name: "FK_Opportunity_Deal_TenantId_RooftopId_DealId",
                schema: "crm",
                table: "Opportunity",
                columns: new[] { "TenantId", "RooftopId", "DealId" },
                principalSchema: "sales",
                principalTable: "Deal",
                principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                onDelete: ReferentialAction.Restrict);

            var rows = string.Join(", ", Tables.Select(t => $"(N'{t.Schema}', N'{t.Table}', N'{AccessFor(t.Table)}')"));
            migrationBuilder.Sql($"INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES {rows};");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Policies are schema-bound to their tables, and TableAccess rows must go before the tables do.
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName IN (N'sales', N'fi');");
            foreach (var (schema, table) in Tables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'{schema}', N'{table}';");

            migrationBuilder.DropForeignKey(
                name: "FK_Opportunity_Deal_TenantId_RooftopId_DealId",
                schema: "crm",
                table: "Opportunity");

            migrationBuilder.DropTable(
                name: "ComplianceCheck",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "CreditApplication",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "CreditReport",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "DealBuyer",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealChecklist",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealCommission",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealDocument",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealFee",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealFinancing",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealGross",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealProduct",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealProposal",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealSalesperson",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealTax",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealTrade",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "DealVehicle",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "FeeSchedule",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "LenderProgram",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "LenderSubmission",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "MenuPresentation",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "ProductRate",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "TaxRule",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "Lender",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "Deal",
                schema: "sales")
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "DealHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "sales")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.DropTable(
                name: "Menu",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "Product",
                schema: "fi");

            migrationBuilder.DropTable(
                name: "TaxJurisdiction",
                schema: "sales");

            migrationBuilder.DropIndex(
                name: "IX_Opportunity_TenantId_RooftopId_DealId",
                schema: "crm",
                table: "Opportunity");

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
