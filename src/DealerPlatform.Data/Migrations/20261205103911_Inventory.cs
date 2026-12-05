using System;
using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class Inventory : Migration
    {
        private static readonly string[] Tables =
        [
            "Appraisal", "FloorPlanLine", "FloorPlanUnit", "IncentiveProgram", "InventoryFeed", "InventoryFeedRun",
            "ReconOrder", "StockUnit", "StockUnitCost", "StockUnitPrice", "Vehicle", "VehicleDescription",
            "VehicleMedia", "VehicleOption"
        ];

        /// <summary>
        /// Cost and price are append-only history (corrections are new rows); incentives are global reference data;
        /// photos are reordered and removed, so media is the one table with delete; the rest are ReadWrite.
        /// </summary>
        private static string AccessFor(string table) => table switch
        {
            "StockUnitCost" or "StockUnitPrice" => "ReadInsert",
            "IncentiveProgram" => "ReadOnly",
            "VehicleMedia" => "ReadWriteDelete",
            _ => "ReadWrite"
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "inventory");

            migrationBuilder.CreateTable(
                name: "FloorPlanLine",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LenderName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    AccountNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CreditLimit = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    InterestRate = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    CurtailmentScheduleJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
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
                    table.PrimaryKey("PK_FloorPlanLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_FloorPlanLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_FloorPlanLine_CurtailmentScheduleJson", "ISJSON([CurtailmentScheduleJson]) = 1");
                    table.ForeignKey(
                        name: "FK_FloorPlanLine_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "IncentiveProgram",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Make = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Model = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Region = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    StartsOn = table.Column<DateOnly>(type: "date", nullable: false),
                    EndsOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IncentiveProgram", x => x.Id);
                    table.CheckConstraint("CK_IncentiveProgram_Dates", "[EndsOn] >= [StartsOn]");
                });

            migrationBuilder.CreateTable(
                name: "InventoryFeed",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Destination = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    MappingConfigJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    IsEnabled = table.Column<bool>(type: "bit", nullable: false),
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
                    table.PrimaryKey("PK_InventoryFeed", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_InventoryFeed_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_InventoryFeed_MappingConfigJson", "ISJSON([MappingConfigJson]) = 1");
                    table.ForeignKey(
                        name: "FK_InventoryFeed_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Vehicle",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Vin = table.Column<string>(type: "nvarchar(17)", maxLength: 17, nullable: true),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Make = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Model = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Trim = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    BodyStyle = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Engine = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Transmission = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Drivetrain = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    FuelType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ExteriorColor = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    InteriorColor = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Doors = table.Column<int>(type: "int", nullable: true),
                    Msrp = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    DecodedJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Vehicle", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Vehicle_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_Vehicle_DecodedJson", "ISJSON([DecodedJson]) = 1");
                });

            migrationBuilder.CreateTable(
                name: "InventoryFeedRun",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InventoryFeedId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    UnitCount = table.Column<int>(type: "int", nullable: false),
                    ErrorMessage = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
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
                    table.PrimaryKey("PK_InventoryFeedRun", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_InventoryFeedRun_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_InventoryFeedRun_InventoryFeed_TenantId_InventoryFeedId",
                        columns: x => new { x.TenantId, x.InventoryFeedId },
                        principalSchema: "inventory",
                        principalTable: "InventoryFeed",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Appraisal",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AppraiserUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Odometer = table.Column<int>(type: "int", nullable: true),
                    ConditionReportJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Acv = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    ReconEstimate = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    MarketDataJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Offer = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Appraisal", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Appraisal_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_Appraisal_ConditionReportJson", "ISJSON([ConditionReportJson]) = 1");
                    table.CheckConstraint("CK_Appraisal_MarketDataJson", "ISJSON([MarketDataJson]) = 1");
                    table.ForeignKey(
                        name: "FK_Appraisal_User_TenantId_AppraiserUserId",
                        columns: x => new { x.TenantId, x.AppraiserUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Appraisal_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockUnit",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Condition = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AcquiredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    AcquisitionType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Odometer = table.Column<int>(type: "int", nullable: true),
                    LotLocation = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    KeyTag = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    IsActiveStock = table.Column<bool>(type: "bit", nullable: false, computedColumnSql: "CAST(CASE WHEN [Status] IN ('Sold','Delivered','Wholesaled','Transferred','Voided') THEN 0 ELSE 1 END AS BIT)", stored: true),
                    DaysInStock = table.Column<int>(type: "int", nullable: false, computedColumnSql: "DATEDIFF(DAY, [AcquiredAt], COALESCE([ClosedAt], SYSUTCDATETIME()))"),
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
                    table.PrimaryKey("PK_StockUnit", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_StockUnit_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_StockUnit_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StockUnit_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockUnit_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VehicleOption",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Msrp = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VehicleOption", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_VehicleOption_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_VehicleOption_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FloorPlanUnit",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FloorPlanLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AmountFinanced = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    FinancedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    NextCurtailmentOn = table.Column<DateOnly>(type: "date", nullable: true),
                    PayoffAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    PaidOffOn = table.Column<DateOnly>(type: "date", nullable: true),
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
                    table.PrimaryKey("PK_FloorPlanUnit", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_FloorPlanUnit_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_FloorPlanUnit_FloorPlanLine_TenantId_FloorPlanLineId",
                        columns: x => new { x.TenantId, x.FloorPlanLineId },
                        principalSchema: "inventory",
                        principalTable: "FloorPlanLine",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FloorPlanUnit_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReconOrder",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    EstimatedCost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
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
                    table.PrimaryKey("PK_ReconOrder", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ReconOrder_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ReconOrder_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockUnitCost",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CostType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    JournalEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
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
                    table.PrimaryKey("PK_StockUnitCost", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_StockUnitCost_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StockUnitCost_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockUnitPrice",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PriceType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    EffectiveFrom = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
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
                    table.PrimaryKey("PK_StockUnitPrice", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_StockUnitPrice_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StockUnitPrice_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VehicleDescription",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Comments = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    HighlightsJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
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
                    table.PrimaryKey("PK_VehicleDescription", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_VehicleDescription_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_VehicleDescription_HighlightsJson", "ISJSON([HighlightsJson]) = 1");
                    table.ForeignKey(
                        name: "FK_VehicleDescription_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VehicleMedia",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Uri = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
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
                    table.PrimaryKey("PK_VehicleMedia", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_VehicleMedia_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_VehicleMedia_StockUnit_TenantId_RooftopId_StockUnitId",
                        columns: x => new { x.TenantId, x.RooftopId, x.StockUnitId },
                        principalSchema: "inventory",
                        principalTable: "StockUnit",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OpportunityVehicle_TenantId_VehicleId",
                schema: "crm",
                table: "OpportunityVehicle",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_Lead_TenantId_VehicleOfInterestId",
                schema: "crm",
                table: "Lead",
                columns: new[] { "TenantId", "VehicleOfInterestId" });

            migrationBuilder.CreateIndex(
                name: "IX_Appraisal_TenantId_AppraiserUserId",
                schema: "inventory",
                table: "Appraisal",
                columns: new[] { "TenantId", "AppraiserUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_Appraisal_TenantId_VehicleId",
                schema: "inventory",
                table: "Appraisal",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_FloorPlanLine_TenantId_RooftopId",
                schema: "inventory",
                table: "FloorPlanLine",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_FloorPlanUnit_TenantId_FloorPlanLineId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "FloorPlanLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_FloorPlanUnit_TenantId_RooftopId_StockUnitId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_FloorPlanUnit_TenantId_StockUnitId",
                schema: "inventory",
                table: "FloorPlanUnit",
                columns: new[] { "TenantId", "StockUnitId" },
                unique: true,
                filter: "[PaidOffOn] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_IncentiveProgram_Make_Region_StartsOn_EndsOn",
                schema: "inventory",
                table: "IncentiveProgram",
                columns: new[] { "Make", "Region", "StartsOn", "EndsOn" });

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeed_TenantId_RooftopId",
                schema: "inventory",
                table: "InventoryFeed",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeed_TenantId_RooftopId_Name",
                schema: "inventory",
                table: "InventoryFeed",
                columns: new[] { "TenantId", "RooftopId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeedRun_TenantId_InventoryFeedId",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "InventoryFeedId" });

            migrationBuilder.CreateIndex(
                name: "IX_InventoryFeedRun_TenantId_InventoryFeedId_StartedAt",
                schema: "inventory",
                table: "InventoryFeedRun",
                columns: new[] { "TenantId", "InventoryFeedId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReconOrder_TenantId_RooftopId_StockUnitId",
                schema: "inventory",
                table: "ReconOrder",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockUnit_TenantId_RooftopId",
                schema: "inventory",
                table: "StockUnit",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockUnit_TenantId_RooftopId_Status",
                schema: "inventory",
                table: "StockUnit",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_StockUnit_TenantId_RooftopId_StockNumber",
                schema: "inventory",
                table: "StockUnit",
                columns: new[] { "TenantId", "RooftopId", "StockNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_StockUnit_ActiveVehicle",
                schema: "inventory",
                table: "StockUnit",
                columns: new[] { "TenantId", "VehicleId" },
                unique: true,
                filter: "[Status] <> 'Sold' AND [Status] <> 'Delivered' AND [Status] <> 'Wholesaled' AND [Status] <> 'Transferred' AND [Status] <> 'Voided'");

            migrationBuilder.CreateIndex(
                name: "IX_StockUnitCost_TenantId_RooftopId_StockUnitId",
                schema: "inventory",
                table: "StockUnitCost",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockUnitPrice_TenantId_RooftopId_StockUnitId_PriceType_EffectiveFrom",
                schema: "inventory",
                table: "StockUnitPrice",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId", "PriceType", "EffectiveFrom" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Vehicle_TenantId_Make_Model_Year",
                schema: "inventory",
                table: "Vehicle",
                columns: new[] { "TenantId", "Make", "Model", "Year" });

            migrationBuilder.CreateIndex(
                name: "IX_Vehicle_TenantId_Vin",
                schema: "inventory",
                table: "Vehicle",
                columns: new[] { "TenantId", "Vin" },
                unique: true,
                filter: "[Vin] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_VehicleDescription_TenantId_RooftopId_StockUnitId",
                schema: "inventory",
                table: "VehicleDescription",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VehicleMedia_TenantId_RooftopId_StockUnitId_SortOrder",
                schema: "inventory",
                table: "VehicleMedia",
                columns: new[] { "TenantId", "RooftopId", "StockUnitId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_VehicleOption_TenantId_VehicleId",
                schema: "inventory",
                table: "VehicleOption",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.AddForeignKey(
                name: "FK_CustomerVehicle_Vehicle_TenantId_VehicleId",
                schema: "crm",
                table: "CustomerVehicle",
                columns: new[] { "TenantId", "VehicleId" },
                principalSchema: "inventory",
                principalTable: "Vehicle",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Lead_Vehicle_TenantId_VehicleOfInterestId",
                schema: "crm",
                table: "Lead",
                columns: new[] { "TenantId", "VehicleOfInterestId" },
                principalSchema: "inventory",
                principalTable: "Vehicle",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_OpportunityVehicle_Vehicle_TenantId_VehicleId",
                schema: "crm",
                table: "OpportunityVehicle",
                columns: new[] { "TenantId", "VehicleId" },
                principalSchema: "inventory",
                principalTable: "Vehicle",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            var rows = string.Join(", ", Tables.Select(t => $"(N'inventory', N'{t}', N'{AccessFor(t)}')"));
            migrationBuilder.Sql($"INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES {rows};");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Policies are schema-bound to their tables, and TableAccess rows must go before the tables do.
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'inventory';");
            foreach (var table in Tables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'inventory', N'{table}';");

            migrationBuilder.DropForeignKey(
                name: "FK_CustomerVehicle_Vehicle_TenantId_VehicleId",
                schema: "crm",
                table: "CustomerVehicle");

            migrationBuilder.DropForeignKey(
                name: "FK_Lead_Vehicle_TenantId_VehicleOfInterestId",
                schema: "crm",
                table: "Lead");

            migrationBuilder.DropForeignKey(
                name: "FK_OpportunityVehicle_Vehicle_TenantId_VehicleId",
                schema: "crm",
                table: "OpportunityVehicle");

            migrationBuilder.DropTable(
                name: "Appraisal",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "FloorPlanUnit",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "IncentiveProgram",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "InventoryFeedRun",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "ReconOrder",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "StockUnitCost",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "StockUnitPrice",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "VehicleDescription",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "VehicleMedia",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "VehicleOption",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "FloorPlanLine",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "InventoryFeed",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "StockUnit",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "Vehicle",
                schema: "inventory");

            migrationBuilder.DropIndex(
                name: "IX_OpportunityVehicle_TenantId_VehicleId",
                schema: "crm",
                table: "OpportunityVehicle");

            migrationBuilder.DropIndex(
                name: "IX_Lead_TenantId_VehicleOfInterestId",
                schema: "crm",
                table: "Lead");

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
