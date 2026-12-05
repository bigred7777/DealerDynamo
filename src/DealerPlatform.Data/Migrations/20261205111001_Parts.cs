using System;
using System.Linq;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class Parts : Migration
    {
        private static readonly string[] Tables =
        [
            "Manufacturer", "Part", "PartCatalog", "PartStock", "PartTransaction", "PartsTicket", "PartsTicketLine",
            "PhysicalCount", "PhysicalInventory", "PurchaseOrder", "PurchaseOrderLine", "Receiving", "ReceivingLine",
            "SpecialOrder", "Vendor"
        ];

        /// <summary>Manufacturer and PartCatalog are global files the app only reads; the ledger is insert-only; the rest is read/write (no deletes).</summary>
        private static string AccessFor(string table) => table switch
        {
            "Manufacturer" or "PartCatalog" => "ReadOnly",
            "PartTransaction" => "ReadInsert",
            _ => "ReadWrite"
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "parts");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ROPart_Tenant_Rooftop_Id",
                schema: "service",
                table: "ROPart",
                columns: new[] { "TenantId", "RooftopId", "Id" });

            migrationBuilder.CreateTable(
                name: "Manufacturer",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Manufacturer", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PartsTicket",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TicketNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ClerkUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SoldAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Subtotal = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    TaxAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Total = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_PartsTicket", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PartsTicket_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PartsTicket_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PartsTicket_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartsTicket_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartsTicket_User_TenantId_ClerkUserId",
                        columns: x => new { x.TenantId, x.ClerkUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PhysicalInventory",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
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
                    table.PrimaryKey("PK_PhysicalInventory", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PhysicalInventory_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PhysicalInventory_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PhysicalInventory_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Vendor",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VendorNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ContactName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Phone = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    PaymentTerms = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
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
                    table.PrimaryKey("PK_Vendor", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Vendor_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "Part",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ManufacturerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    BinLocation = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Source = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Class = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    List = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    StockingStatus = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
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
                    table.PrimaryKey("PK_Part", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Part_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_Part_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Part_Manufacturer_ManufacturerId",
                        column: x => x.ManufacturerId,
                        principalSchema: "parts",
                        principalTable: "Manufacturer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Part_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PartCatalog",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ManufacturerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ListPrice = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    SupersededByPartNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartCatalog", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PartCatalog_Manufacturer_ManufacturerId",
                        column: x => x.ManufacturerId,
                        principalSchema: "parts",
                        principalTable: "Manufacturer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PurchaseOrder",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PoNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    VendorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    OrderedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ExpectedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Memo = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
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
                    table.PrimaryKey("PK_PurchaseOrder", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PurchaseOrder_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PurchaseOrder_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PurchaseOrder_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrder_Vendor_TenantId_VendorId",
                        columns: x => new { x.TenantId, x.VendorId },
                        principalSchema: "parts",
                        principalTable: "Vendor",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PartsTicketLine",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartsTicketId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_PartsTicketLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PartsTicketLine_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PartsTicketLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PartsTicketLine_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartsTicketLine_PartsTicket_TenantId_RooftopId_PartsTicketId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartsTicketId },
                        principalSchema: "parts",
                        principalTable: "PartsTicket",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PartStock",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OnHand = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    OnOrder = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Reserved = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Min = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Max = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    LastSaleAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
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
                    table.PrimaryKey("PK_PartStock", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_PartStock_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_PartStock_Reserved", "[Reserved] >= 0");
                    table.ForeignKey(
                        name: "FK_PartStock_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PhysicalCount",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PhysicalInventoryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExpectedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    CountedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Variance = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false, computedColumnSql: "[CountedQty] - [ExpectedQty]", stored: true),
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
                    table.PrimaryKey("PK_PhysicalCount", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_PhysicalCount_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PhysicalCount_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PhysicalCount_PhysicalInventory_TenantId_RooftopId_PhysicalInventoryId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PhysicalInventoryId },
                        principalSchema: "parts",
                        principalTable: "PhysicalInventory",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PurchaseOrderLine",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    QtyOrdered = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_PurchaseOrderLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PurchaseOrderLine_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PurchaseOrderLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_PurchaseOrderLine_Qty", "[QtyOrdered] > 0");
                    table.ForeignKey(
                        name: "FK_PurchaseOrderLine_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrderLine_PurchaseOrder_TenantId_RooftopId_PurchaseOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PurchaseOrderId },
                        principalSchema: "parts",
                        principalTable: "PurchaseOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Receiving",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VendorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PackingSlipNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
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
                    table.PrimaryKey("PK_Receiving", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Receiving_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_Receiving_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Receiving_PurchaseOrder_TenantId_RooftopId_PurchaseOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PurchaseOrderId },
                        principalSchema: "parts",
                        principalTable: "PurchaseOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Receiving_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Receiving_Vendor_TenantId_VendorId",
                        columns: x => new { x.TenantId, x.VendorId },
                        principalSchema: "parts",
                        principalTable: "Vendor",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SpecialOrder",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PurchaseOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Quantity = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Deposit = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    NotifiedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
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
                    table.PrimaryKey("PK_SpecialOrder", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_SpecialOrder_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_SpecialOrder_Deposit", "[Deposit] >= 0");
                    table.ForeignKey(
                        name: "FK_SpecialOrder_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SpecialOrder_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SpecialOrder_PurchaseOrderLine_TenantId_RooftopId_PurchaseOrderLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PurchaseOrderLineId },
                        principalSchema: "parts",
                        principalTable: "PurchaseOrderLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SpecialOrder_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReceivingLine",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReceivingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    PurchaseOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    QtyReceived = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_ReceivingLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_ReceivingLine_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_ReceivingLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ReceivingLine_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceivingLine_PurchaseOrderLine_TenantId_RooftopId_PurchaseOrderLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PurchaseOrderLineId },
                        principalSchema: "parts",
                        principalTable: "PurchaseOrderLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceivingLine_Receiving_TenantId_RooftopId_ReceivingId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ReceivingId },
                        principalSchema: "parts",
                        principalTable: "Receiving",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PartTransaction",
                schema: "parts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    PartsTicketLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RoPartId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReceivingLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Memo = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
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
                    table.PrimaryKey("PK_PartTransaction", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_PartTransaction_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_PartTransaction_Quantity", "[Quantity] <> 0");
                    table.ForeignKey(
                        name: "FK_PartTransaction_Part_TenantId_RooftopId_PartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartId },
                        principalSchema: "parts",
                        principalTable: "Part",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartTransaction_PartsTicketLine_TenantId_RooftopId_PartsTicketLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PartsTicketLineId },
                        principalSchema: "parts",
                        principalTable: "PartsTicketLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartTransaction_ROPart_TenantId_RooftopId_RoPartId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RoPartId },
                        principalSchema: "service",
                        principalTable: "ROPart",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartTransaction_ReceivingLine_TenantId_RooftopId_ReceivingLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ReceivingLineId },
                        principalSchema: "parts",
                        principalTable: "ReceivingLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ROPart_TenantId_RooftopId_PartId",
                schema: "service",
                table: "ROPart",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_Manufacturer_Code",
                schema: "parts",
                table: "Manufacturer",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Part_ManufacturerId",
                schema: "parts",
                table: "Part",
                column: "ManufacturerId");

            migrationBuilder.CreateIndex(
                name: "IX_Part_TenantId_RooftopId",
                schema: "parts",
                table: "Part",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_Part_TenantId_RooftopId_ManufacturerId_PartNumber",
                schema: "parts",
                table: "Part",
                columns: new[] { "TenantId", "RooftopId", "ManufacturerId", "PartNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartCatalog_ManufacturerId_PartNumber",
                schema: "parts",
                table: "PartCatalog",
                columns: new[] { "ManufacturerId", "PartNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicket_TenantId_ClerkUserId",
                schema: "parts",
                table: "PartsTicket",
                columns: new[] { "TenantId", "ClerkUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicket_TenantId_CustomerId",
                schema: "parts",
                table: "PartsTicket",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicket_TenantId_RooftopId",
                schema: "parts",
                table: "PartsTicket",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicket_TenantId_RooftopId_TicketNumber",
                schema: "parts",
                table: "PartsTicket",
                columns: new[] { "TenantId", "RooftopId", "TicketNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicketLine_TenantId_PartId",
                schema: "parts",
                table: "PartsTicketLine",
                columns: new[] { "TenantId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicketLine_TenantId_PartsTicketId_LineNumber",
                schema: "parts",
                table: "PartsTicketLine",
                columns: new[] { "TenantId", "PartsTicketId", "LineNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicketLine_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "PartsTicketLine",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartsTicketLine_TenantId_RooftopId_PartsTicketId",
                schema: "parts",
                table: "PartsTicketLine",
                columns: new[] { "TenantId", "RooftopId", "PartsTicketId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartStock_TenantId_PartId",
                schema: "parts",
                table: "PartStock",
                columns: new[] { "TenantId", "PartId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartStock_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "PartStock",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartTransaction_TenantId_PartId_OccurredAt",
                schema: "parts",
                table: "PartTransaction",
                columns: new[] { "TenantId", "PartId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PartTransaction_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "PartTransaction",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartTransaction_TenantId_RooftopId_PartsTicketLineId",
                schema: "parts",
                table: "PartTransaction",
                columns: new[] { "TenantId", "RooftopId", "PartsTicketLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartTransaction_TenantId_RooftopId_ReceivingLineId",
                schema: "parts",
                table: "PartTransaction",
                columns: new[] { "TenantId", "RooftopId", "ReceivingLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_PartTransaction_TenantId_RooftopId_RoPartId",
                schema: "parts",
                table: "PartTransaction",
                columns: new[] { "TenantId", "RooftopId", "RoPartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalCount_TenantId_PhysicalInventoryId_PartId",
                schema: "parts",
                table: "PhysicalCount",
                columns: new[] { "TenantId", "PhysicalInventoryId", "PartId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalCount_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "PhysicalCount",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalCount_TenantId_RooftopId_PhysicalInventoryId",
                schema: "parts",
                table: "PhysicalCount",
                columns: new[] { "TenantId", "RooftopId", "PhysicalInventoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalInventory_TenantId_RooftopId",
                schema: "parts",
                table: "PhysicalInventory",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalInventory_TenantId_RooftopId_Status",
                schema: "parts",
                table: "PhysicalInventory",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrder_TenantId_RooftopId",
                schema: "parts",
                table: "PurchaseOrder",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrder_TenantId_RooftopId_PoNumber",
                schema: "parts",
                table: "PurchaseOrder",
                columns: new[] { "TenantId", "RooftopId", "PoNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrder_TenantId_RooftopId_Status",
                schema: "parts",
                table: "PurchaseOrder",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrder_TenantId_VendorId",
                schema: "parts",
                table: "PurchaseOrder",
                columns: new[] { "TenantId", "VendorId" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderLine_TenantId_PartId",
                schema: "parts",
                table: "PurchaseOrderLine",
                columns: new[] { "TenantId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderLine_TenantId_PurchaseOrderId_LineNumber",
                schema: "parts",
                table: "PurchaseOrderLine",
                columns: new[] { "TenantId", "PurchaseOrderId", "LineNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderLine_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "PurchaseOrderLine",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderLine_TenantId_RooftopId_PurchaseOrderId",
                schema: "parts",
                table: "PurchaseOrderLine",
                columns: new[] { "TenantId", "RooftopId", "PurchaseOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_Receiving_TenantId_RooftopId",
                schema: "parts",
                table: "Receiving",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_Receiving_TenantId_RooftopId_PurchaseOrderId",
                schema: "parts",
                table: "Receiving",
                columns: new[] { "TenantId", "RooftopId", "PurchaseOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_Receiving_TenantId_RooftopId_VendorId_PackingSlipNumber",
                schema: "parts",
                table: "Receiving",
                columns: new[] { "TenantId", "RooftopId", "VendorId", "PackingSlipNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Receiving_TenantId_VendorId",
                schema: "parts",
                table: "Receiving",
                columns: new[] { "TenantId", "VendorId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReceivingLine_TenantId_PartId",
                schema: "parts",
                table: "ReceivingLine",
                columns: new[] { "TenantId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReceivingLine_TenantId_ReceivingId_LineNumber",
                schema: "parts",
                table: "ReceivingLine",
                columns: new[] { "TenantId", "ReceivingId", "LineNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceivingLine_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "ReceivingLine",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReceivingLine_TenantId_RooftopId_PurchaseOrderLineId",
                schema: "parts",
                table: "ReceivingLine",
                columns: new[] { "TenantId", "RooftopId", "PurchaseOrderLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReceivingLine_TenantId_RooftopId_ReceivingId",
                schema: "parts",
                table: "ReceivingLine",
                columns: new[] { "TenantId", "RooftopId", "ReceivingId" });

            migrationBuilder.CreateIndex(
                name: "IX_SpecialOrder_TenantId_CustomerId",
                schema: "parts",
                table: "SpecialOrder",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_SpecialOrder_TenantId_RooftopId_PartId",
                schema: "parts",
                table: "SpecialOrder",
                columns: new[] { "TenantId", "RooftopId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_SpecialOrder_TenantId_RooftopId_PurchaseOrderLineId",
                schema: "parts",
                table: "SpecialOrder",
                columns: new[] { "TenantId", "RooftopId", "PurchaseOrderLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_SpecialOrder_TenantId_RooftopId_RepairOrderId",
                schema: "parts",
                table: "SpecialOrder",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_SpecialOrder_TenantId_RooftopId_Status",
                schema: "parts",
                table: "SpecialOrder",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Vendor_TenantId_VendorNumber",
                schema: "parts",
                table: "Vendor",
                columns: new[] { "TenantId", "VendorNumber" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ROPart_Part_TenantId_RooftopId_PartId",
                schema: "service",
                table: "ROPart",
                columns: new[] { "TenantId", "RooftopId", "PartId" },
                principalSchema: "parts",
                principalTable: "Part",
                principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                onDelete: ReferentialAction.Restrict);

            foreach (var batch in SqlScripts.GetBatches("600_parts_transaction_triggers"))
                migrationBuilder.Sql(batch);

            var rows = string.Join(", ", Tables.Select(t => $"(N'parts', N'{t}', N'{AccessFor(t)}')"));
            migrationBuilder.Sql($"INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES {rows};");
            // On-hand (and the keys/last-sale it depends on) change only through the ledger trigger; trg_PartStock_InsertGuard covers INSERT. Kept in the manifest so usp_ApplyGrants re-applies it.
            migrationBuilder.Sql("INSERT security.ColumnDeny (SchemaName, TableName, ColumnName, Permission) VALUES (N'parts', N'PartStock', N'OnHand', N'UPDATE'), (N'parts', N'PartStock', N'PartId', N'UPDATE'), (N'parts', N'PartStock', N'LastSaleAt', N'UPDATE');");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Policies are schema-bound to their tables, and manifest rows must go before the tables do.
            migrationBuilder.Sql("DELETE security.ColumnDeny WHERE SchemaName = N'parts';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'parts';");
            foreach (var table in Tables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'parts', N'{table}';");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS parts.trg_PartStock_InsertGuard;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS parts.trg_PartTransaction_Apply;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS parts.trg_PartTransaction_NoChange;");

            migrationBuilder.DropForeignKey(
                name: "FK_ROPart_Part_TenantId_RooftopId_PartId",
                schema: "service",
                table: "ROPart");

            migrationBuilder.DropTable(
                name: "PartCatalog",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PartStock",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PartTransaction",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PhysicalCount",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "SpecialOrder",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PartsTicketLine",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "ReceivingLine",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PhysicalInventory",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PartsTicket",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PurchaseOrderLine",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "Receiving",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "Part",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "PurchaseOrder",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "Manufacturer",
                schema: "parts");

            migrationBuilder.DropTable(
                name: "Vendor",
                schema: "parts");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ROPart_Tenant_Rooftop_Id",
                schema: "service",
                table: "ROPart");

            migrationBuilder.DropIndex(
                name: "IX_ROPart_TenantId_RooftopId_PartId",
                schema: "service",
                table: "ROPart");

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
