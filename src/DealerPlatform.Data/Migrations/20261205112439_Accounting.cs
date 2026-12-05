using System;
using System.Linq;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class Accounting : Migration
    {
        private static readonly string[] Tables =
        [
            "AccountingCompany", "Account", "FiscalPeriod", "JournalSource", "JournalEntry", "JournalLine", "AccountBalance"
        ];

        /// <summary>The ledger is readable but written only by accounting.usp_PostJournalEntry (explicit DENY on writes for dp_app); the rest is read/write, never deleted.</summary>
        private static string AccessFor(string table) => table switch
        {
            "JournalEntry" or "JournalLine" or "AccountBalance" => "ReadProcWrite",
            _ => "ReadWrite"
        };

        private const string AccessValues = "N'ReadWriteDelete', N'ReadWrite', N'ReadInsert', N'ReadOnly', N'ProcOnly', N'None'";

        /// <summary>
        /// Ruling R11 adds AppAccess 'ReadProcWrite'. The Security migration's scripts (001, 005) now carry it for new databases;
        /// this re-applies the constraint and usp_ApplyGrants so databases migrated before the change converge. Idempotent.
        /// </summary>
        private static void SetAccessValues(MigrationBuilder migrationBuilder, string values)
        {
            migrationBuilder.Sql("ALTER TABLE security.TableAccess DROP CONSTRAINT IF EXISTS CK_TableAccess_AppAccess;");
            migrationBuilder.Sql($"ALTER TABLE security.TableAccess ADD CONSTRAINT CK_TableAccess_AppAccess CHECK (AppAccess IN ({values}));");
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            SetAccessValues(migrationBuilder, AccessValues.Replace("N'ProcOnly'", "N'ReadProcWrite', N'ProcOnly'"));
            migrationBuilder.Sql(SqlScripts.GetBatches("005_table_access_and_grants").Single(b => b.Contains("PROCEDURE security.usp_ApplyGrants")));

            migrationBuilder.EnsureSchema(
                name: "accounting");

            migrationBuilder.CreateTable(
                name: "AccountingCompany",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    LegalName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    DealerNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    FiscalYearStartMonth = table.Column<int>(type: "int", nullable: false),
                    BaseCurrency = table.Column<string>(type: "nchar(3)", fixedLength: true, maxLength: 3, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountingCompany", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_AccountingCompany_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_AccountingCompany_BaseCurrency", "LEN([BaseCurrency]) = 3");
                    table.CheckConstraint("CK_AccountingCompany_FiscalYearStartMonth", "[FiscalYearStartMonth] BETWEEN 1 AND 12");
                });

            migrationBuilder.CreateTable(
                name: "JournalSource",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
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
                    table.PrimaryKey("PK_JournalSource", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_JournalSource_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "Account",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ControlType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    DepartmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OemStatementLine = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountingCompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Account", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Account_Tenant_Company_Id", x => new { x.TenantId, x.AccountingCompanyId, x.Id });
                    table.UniqueConstraint("UX_Account_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Account_AccountingCompany_TenantId_AccountingCompanyId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId },
                        principalSchema: "accounting",
                        principalTable: "AccountingCompany",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Account_Department_TenantId_DepartmentId",
                        columns: x => new { x.TenantId, x.DepartmentId },
                        principalSchema: "platform",
                        principalTable: "Department",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FiscalPeriod",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Period = table.Column<int>(type: "int", nullable: false),
                    StartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountingCompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FiscalPeriod", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_FiscalPeriod_Tenant_Company_Id", x => new { x.TenantId, x.AccountingCompanyId, x.Id });
                    table.UniqueConstraint("UX_FiscalPeriod_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_FiscalPeriod_Dates", "[EndDate] >= [StartDate]");
                    table.CheckConstraint("CK_FiscalPeriod_Period", "[Period] BETWEEN 1 AND 13");
                    table.ForeignKey(
                        name: "FK_FiscalPeriod_AccountingCompany_TenantId_AccountingCompanyId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId },
                        principalSchema: "accounting",
                        principalTable: "AccountingCompany",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AccountBalance",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DepartmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "'00000000-0000-0000-0000-000000000000'"),
                    DebitTotal = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    CreditTotal = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountingCompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountBalance", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_AccountBalance_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_AccountBalance_Totals", "[DebitTotal] >= 0 AND [CreditTotal] >= 0");
                    table.ForeignKey(
                        name: "FK_AccountBalance_Account_TenantId_AccountingCompanyId_AccountId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.AccountId },
                        principalSchema: "accounting",
                        principalTable: "Account",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountBalance_AccountingCompany_TenantId_AccountingCompanyId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId },
                        principalSchema: "accounting",
                        principalTable: "AccountingCompany",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountBalance_FiscalPeriod_TenantId_AccountingCompanyId_PeriodId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.PeriodId },
                        principalSchema: "accounting",
                        principalTable: "FiscalPeriod",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "JournalEntry",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<long>(type: "bigint", nullable: false),
                    SourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceDocumentType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    SourceDocumentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PostingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ReversesEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountingCompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JournalEntry", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_JournalEntry_Tenant_Company_Id", x => new { x.TenantId, x.AccountingCompanyId, x.Id });
                    table.UniqueConstraint("UX_JournalEntry_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_JournalEntry_NotSelfReversing", "[ReversesEntryId] IS NULL OR [ReversesEntryId] <> [Id]");
                    table.ForeignKey(
                        name: "FK_JournalEntry_AccountingCompany_TenantId_AccountingCompanyId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId },
                        principalSchema: "accounting",
                        principalTable: "AccountingCompany",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalEntry_FiscalPeriod_TenantId_AccountingCompanyId_PeriodId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.PeriodId },
                        principalSchema: "accounting",
                        principalTable: "FiscalPeriod",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalEntry_JournalEntry_TenantId_AccountingCompanyId_ReversesEntryId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.ReversesEntryId },
                        principalSchema: "accounting",
                        principalTable: "JournalEntry",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalEntry_JournalSource_TenantId_SourceId",
                        columns: x => new { x.TenantId, x.SourceId },
                        principalSchema: "accounting",
                        principalTable: "JournalSource",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "JournalLine",
                schema: "accounting",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNo = table.Column<int>(type: "int", nullable: false),
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Debit = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    Credit = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    ControlNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    DepartmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RooftopId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Memo = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountingCompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JournalLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_JournalLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_JournalLine_DebitXorCredit", "([Debit] > 0 AND [Credit] = 0) OR ([Credit] > 0 AND [Debit] = 0)");
                    table.ForeignKey(
                        name: "FK_JournalLine_Account_TenantId_AccountingCompanyId_AccountId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.AccountId },
                        principalSchema: "accounting",
                        principalTable: "Account",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalLine_AccountingCompany_TenantId_AccountingCompanyId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId },
                        principalSchema: "accounting",
                        principalTable: "AccountingCompany",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalLine_Department_TenantId_DepartmentId",
                        columns: x => new { x.TenantId, x.DepartmentId },
                        principalSchema: "platform",
                        principalTable: "Department",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalLine_JournalEntry_TenantId_AccountingCompanyId_EntryId",
                        columns: x => new { x.TenantId, x.AccountingCompanyId, x.EntryId },
                        principalSchema: "accounting",
                        principalTable: "JournalEntry",
                        principalColumns: new[] { "TenantId", "AccountingCompanyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JournalLine_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StockUnitCost_TenantId_JournalEntryId",
                schema: "inventory",
                table: "StockUnitCost",
                columns: new[] { "TenantId", "JournalEntryId" });

            migrationBuilder.CreateIndex(
                name: "IX_Rooftop_TenantId_AccountingCompanyId",
                schema: "platform",
                table: "Rooftop",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_Account_TenantId_AccountingCompanyId",
                schema: "accounting",
                table: "Account",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_Account_TenantId_AccountingCompanyId_Number",
                schema: "accounting",
                table: "Account",
                columns: new[] { "TenantId", "AccountingCompanyId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Account_TenantId_DepartmentId",
                schema: "accounting",
                table: "Account",
                columns: new[] { "TenantId", "DepartmentId" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountBalance_TenantId_AccountId_PeriodId_DepartmentId",
                schema: "accounting",
                table: "AccountBalance",
                columns: new[] { "TenantId", "AccountId", "PeriodId", "DepartmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccountBalance_TenantId_AccountingCompanyId",
                schema: "accounting",
                table: "AccountBalance",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountBalance_TenantId_AccountingCompanyId_AccountId",
                schema: "accounting",
                table: "AccountBalance",
                columns: new[] { "TenantId", "AccountingCompanyId", "AccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountBalance_TenantId_AccountingCompanyId_PeriodId",
                schema: "accounting",
                table: "AccountBalance",
                columns: new[] { "TenantId", "AccountingCompanyId", "PeriodId" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountingCompany_TenantId_Name",
                schema: "accounting",
                table: "AccountingCompany",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FiscalPeriod_TenantId_AccountingCompanyId",
                schema: "accounting",
                table: "FiscalPeriod",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_FiscalPeriod_TenantId_AccountingCompanyId_StartDate_EndDate",
                schema: "accounting",
                table: "FiscalPeriod",
                columns: new[] { "TenantId", "AccountingCompanyId", "StartDate", "EndDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FiscalPeriod_TenantId_AccountingCompanyId_Year_Period",
                schema: "accounting",
                table: "FiscalPeriod",
                columns: new[] { "TenantId", "AccountingCompanyId", "Year", "Period" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntry_TenantId_AccountingCompanyId",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntry_TenantId_AccountingCompanyId_Number",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "AccountingCompanyId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntry_TenantId_AccountingCompanyId_PeriodId",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "AccountingCompanyId", "PeriodId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntry_TenantId_AccountingCompanyId_ReversesEntryId",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "AccountingCompanyId", "ReversesEntryId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntry_TenantId_SourceId",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "SourceId" });

            migrationBuilder.CreateIndex(
                name: "UX_JournalEntry_ReversesEntryId",
                schema: "accounting",
                table: "JournalEntry",
                column: "ReversesEntryId",
                unique: true,
                filter: "[ReversesEntryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_JournalEntry_SourceDocument",
                schema: "accounting",
                table: "JournalEntry",
                columns: new[] { "TenantId", "AccountingCompanyId", "SourceDocumentType", "SourceDocumentId" },
                unique: true,
                filter: "[SourceDocumentId] IS NOT NULL AND [ReversesEntryId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_AccountId_ControlNumber",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "AccountId", "ControlNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_AccountingCompanyId",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "AccountingCompanyId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_AccountingCompanyId_AccountId",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "AccountingCompanyId", "AccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_AccountingCompanyId_EntryId",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "AccountingCompanyId", "EntryId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_DepartmentId",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "DepartmentId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_EntryId_LineNo",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "EntryId", "LineNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JournalLine_TenantId_RooftopId",
                schema: "accounting",
                table: "JournalLine",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_JournalSource_TenantId_Code",
                schema: "accounting",
                table: "JournalSource",
                columns: new[] { "TenantId", "Code" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Rooftop_AccountingCompany_TenantId_AccountingCompanyId",
                schema: "platform",
                table: "Rooftop",
                columns: new[] { "TenantId", "AccountingCompanyId" },
                principalSchema: "accounting",
                principalTable: "AccountingCompany",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_StockUnitCost_JournalEntry_TenantId_JournalEntryId",
                schema: "inventory",
                table: "StockUnitCost",
                columns: new[] { "TenantId", "JournalEntryId" },
                principalSchema: "accounting",
                principalTable: "JournalEntry",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            foreach (var script in new[] { "700_journal_line_tvp", "701_usp_post_journal_entry", "702_ledger_immutability" })
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);

            var rows = string.Join(", ", Tables.Select(t => $"(N'accounting', N'{t}', N'{AccessFor(t)}')"));
            migrationBuilder.Sql($"INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES {rows};");
            // EXECUTE on accounting.JournalLineInput follows from this row (usp_ApplyGrants grants the types of listed procedures).
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'accounting', N'usp_PostJournalEntry');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Manifest rows and policies go before the tables (policies are schema-bound).
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'accounting';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'accounting';");
            foreach (var table in Tables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'accounting', N'{table}';");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS accounting.trg_JournalEntry_NoChange;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS accounting.trg_JournalLine_NoChange;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS accounting.usp_PostJournalEntry;");
            migrationBuilder.Sql("DROP TYPE IF EXISTS accounting.JournalLineInput;");
            // No ReadProcWrite rows remain once the accounting rows are gone; usp_ApplyGrants keeps handling the value harmlessly.
            SetAccessValues(migrationBuilder, AccessValues);

            migrationBuilder.DropForeignKey(
                name: "FK_Rooftop_AccountingCompany_TenantId_AccountingCompanyId",
                schema: "platform",
                table: "Rooftop");

            migrationBuilder.DropForeignKey(
                name: "FK_StockUnitCost_JournalEntry_TenantId_JournalEntryId",
                schema: "inventory",
                table: "StockUnitCost");

            migrationBuilder.DropTable(
                name: "AccountBalance",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "JournalLine",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "Account",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "JournalEntry",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "FiscalPeriod",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "JournalSource",
                schema: "accounting");

            migrationBuilder.DropTable(
                name: "AccountingCompany",
                schema: "accounting");

            migrationBuilder.DropIndex(
                name: "IX_StockUnitCost_TenantId_JournalEntryId",
                schema: "inventory",
                table: "StockUnitCost");

            migrationBuilder.DropIndex(
                name: "IX_Rooftop_TenantId_AccountingCompanyId",
                schema: "platform",
                table: "Rooftop");

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
