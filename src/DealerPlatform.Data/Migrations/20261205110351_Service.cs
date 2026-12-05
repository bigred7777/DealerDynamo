using System;
using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class Service : Migration
    {
        private static readonly string[] Tables =
        [
            "DeclinedService", "InspectionItem", "LaborRate", "LoanerAgreement", "LoanerVehicle", "MultiPointInspection",
            "OpCode", "PayType", "Recall", "ROFee", "ROLabor", "ROLine", "ROPart", "ROSublet", "RepairOrder",
            "ServiceAppointment", "ServiceContractClaim", "ServiceReminder", "TechTimePunch", "Technician",
            "VehicleRecall", "WarrantyClaim"
        ];

        /// <summary>Recall is a global catalog the app only reads; everything else is tenant data the app reads and writes (no deletes).</summary>
        private static string AccessFor(string table) => table == "Recall" ? "ReadOnly" : "ReadWrite";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "service");

            migrationBuilder.CreateTable(
                name: "LoanerVehicle",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FleetNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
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
                    table.PrimaryKey("PK_LoanerVehicle", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_LoanerVehicle_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_LoanerVehicle_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_LoanerVehicle_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LoanerVehicle_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PayType",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Category = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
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
                    table.PrimaryKey("PK_PayType", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_PayType_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_PayType_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_PayType_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Recall",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampaignNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Make = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    IssuedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Recall", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RepairOrder",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RONumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AdvisorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    PromisedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    OdometerIn = table.Column<int>(type: "int", nullable: true),
                    OdometerOut = table.Column<int>(type: "int", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    TagNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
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
                    table.PrimaryKey("PK_RepairOrder", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_RepairOrder_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_RepairOrder_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_RepairOrder_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RepairOrder_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RepairOrder_User_TenantId_AdvisorId",
                        columns: x => new { x.TenantId, x.AdvisorId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RepairOrder_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ServiceAppointment",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AdvisorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ScheduledAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    Concerns = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Transport = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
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
                    table.PrimaryKey("PK_ServiceAppointment", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ServiceAppointment_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ServiceAppointment_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceAppointment_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceAppointment_User_TenantId_AdvisorId",
                        columns: x => new { x.TenantId, x.AdvisorId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceAppointment_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ServiceReminder",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReminderType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                    DueMileage = table.Column<int>(type: "int", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CampaignId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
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
                    table.PrimaryKey("PK_ServiceReminder", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ServiceReminder_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ServiceReminder_Campaign_TenantId_CampaignId",
                        columns: x => new { x.TenantId, x.CampaignId },
                        principalSchema: "crm",
                        principalTable: "Campaign",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceReminder_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceReminder_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ServiceReminder_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Technician",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SkillLevel = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    PayPlan = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Team = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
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
                    table.PrimaryKey("PK_Technician", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_Technician_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_Technician_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_Technician_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Technician_User_TenantId_UserId",
                        columns: x => new { x.TenantId, x.UserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LaborRate",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PayTypeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Department = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Rate = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    EffectiveFrom = table.Column<DateOnly>(type: "date", nullable: false),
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
                    table.PrimaryKey("PK_LaborRate", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LaborRate_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_LaborRate_Rate", "[Rate] >= 0");
                    table.ForeignKey(
                        name: "FK_LaborRate_PayType_TenantId_RooftopId_PayTypeId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PayTypeId },
                        principalSchema: "service",
                        principalTable: "PayType",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LaborRate_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OpCode",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    DefaultHours = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    PayTypeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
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
                    table.PrimaryKey("PK_OpCode", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_OpCode_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_OpCode_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_OpCode_PayType_TenantId_RooftopId_PayTypeId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PayTypeId },
                        principalSchema: "service",
                        principalTable: "PayType",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OpCode_Rooftop_TenantId_RooftopId",
                        columns: x => new { x.TenantId, x.RooftopId },
                        principalSchema: "platform",
                        principalTable: "Rooftop",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VehicleRecall",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RecallId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RemedyAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VehicleRecall", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_VehicleRecall_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_VehicleRecall_Recall_RecallId",
                        column: x => x.RecallId,
                        principalSchema: "service",
                        principalTable: "Recall",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VehicleRecall_Vehicle_TenantId_VehicleId",
                        columns: x => new { x.TenantId, x.VehicleId },
                        principalSchema: "inventory",
                        principalTable: "Vehicle",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LoanerAgreement",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LoanerVehicleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OutAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    DueAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ReturnedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    OdometerOut = table.Column<int>(type: "int", nullable: true),
                    OdometerIn = table.Column<int>(type: "int", nullable: true),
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
                    table.PrimaryKey("PK_LoanerAgreement", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_LoanerAgreement_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_LoanerAgreement_Customer_TenantId_CustomerId",
                        columns: x => new { x.TenantId, x.CustomerId },
                        principalSchema: "crm",
                        principalTable: "Customer",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LoanerAgreement_LoanerVehicle_TenantId_RooftopId_LoanerVehicleId",
                        columns: x => new { x.TenantId, x.RooftopId, x.LoanerVehicleId },
                        principalSchema: "service",
                        principalTable: "LoanerVehicle",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LoanerAgreement_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ROFee",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FeeType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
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
                    table.PrimaryKey("PK_ROFee", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ROFee_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ROFee_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MultiPointInspection",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TechnicianId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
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
                    table.PrimaryKey("PK_MultiPointInspection", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_MultiPointInspection_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_MultiPointInspection_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_MultiPointInspection_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MultiPointInspection_Technician_TenantId_RooftopId_TechnicianId",
                        columns: x => new { x.TenantId, x.RooftopId, x.TechnicianId },
                        principalSchema: "service",
                        principalTable: "Technician",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ROLine",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    Complaint = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Cause = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Correction = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    OpCodeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PayTypeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TechnicianId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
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
                    table.PrimaryKey("PK_ROLine", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_ROLine_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_ROLine_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ROLine_OpCode_TenantId_RooftopId_OpCodeId",
                        columns: x => new { x.TenantId, x.RooftopId, x.OpCodeId },
                        principalSchema: "service",
                        principalTable: "OpCode",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ROLine_PayType_TenantId_RooftopId_PayTypeId",
                        columns: x => new { x.TenantId, x.RooftopId, x.PayTypeId },
                        principalSchema: "service",
                        principalTable: "PayType",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ROLine_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ROLine_Technician_TenantId_RooftopId_TechnicianId",
                        columns: x => new { x.TenantId, x.RooftopId, x.TechnicianId },
                        principalSchema: "service",
                        principalTable: "Technician",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "InspectionItem",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InspectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Category = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Rating = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RecommendedWork = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    EstimatedAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    MediaJson = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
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
                    table.PrimaryKey("PK_InspectionItem", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("AK_InspectionItem_Tenant_Rooftop_Id", x => new { x.TenantId, x.RooftopId, x.Id });
                    table.UniqueConstraint("UX_InspectionItem_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_InspectionItem_MediaJson", "ISJSON([MediaJson]) = 1");
                    table.ForeignKey(
                        name: "FK_InspectionItem_MultiPointInspection_TenantId_RooftopId_InspectionId",
                        columns: x => new { x.TenantId, x.RooftopId, x.InspectionId },
                        principalSchema: "service",
                        principalTable: "MultiPointInspection",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ROLabor",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TechnicianId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ActualHours = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    FlagHours = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    LaborRate = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_ROLabor", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ROLabor_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_ROLabor_Hours", "[ActualHours] >= 0 AND [FlagHours] >= 0");
                    table.ForeignKey(
                        name: "FK_ROLabor_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ROLabor_Technician_TenantId_RooftopId_TechnicianId",
                        columns: x => new { x.TenantId, x.RooftopId, x.TechnicianId },
                        principalSchema: "service",
                        principalTable: "Technician",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ROPart",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Sale = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_ROPart", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ROPart_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ROPart_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ROSublet",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Vendor = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Cost = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    Sale = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_ROSublet", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ROSublet_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ROSublet_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ServiceContractClaim",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContractNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Provider = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ClaimedAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    PaidAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_ServiceContractClaim", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ServiceContractClaim_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ServiceContractClaim_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TechTimePunch",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TechnicianId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ClockOnAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ClockOffAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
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
                    table.PrimaryKey("PK_TechTimePunch", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_TechTimePunch_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_TechTimePunch_ClockOff", "[ClockOffAt] IS NULL OR [ClockOffAt] > [ClockOnAt]");
                    table.ForeignKey(
                        name: "FK_TechTimePunch_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TechTimePunch_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TechTimePunch_Technician_TenantId_RooftopId_TechnicianId",
                        columns: x => new { x.TenantId, x.RooftopId, x.TechnicianId },
                        principalSchema: "service",
                        principalTable: "Technician",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WarrantyClaim",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ROLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClaimNumber = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ClaimedAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    PaidAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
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
                    table.PrimaryKey("PK_WarrantyClaim", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_WarrantyClaim_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_WarrantyClaim_ROLine_TenantId_RooftopId_ROLineId",
                        columns: x => new { x.TenantId, x.RooftopId, x.ROLineId },
                        principalSchema: "service",
                        principalTable: "ROLine",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeclinedService",
                schema: "service",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RepairOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InspectionItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    EstimatedAmount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: true),
                    DeclinedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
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
                    table.PrimaryKey("PK_DeclinedService", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_DeclinedService_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_DeclinedService_InspectionItem_TenantId_RooftopId_InspectionItemId",
                        columns: x => new { x.TenantId, x.RooftopId, x.InspectionItemId },
                        principalSchema: "service",
                        principalTable: "InspectionItem",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DeclinedService_RepairOrder_TenantId_RooftopId_RepairOrderId",
                        columns: x => new { x.TenantId, x.RooftopId, x.RepairOrderId },
                        principalSchema: "service",
                        principalTable: "RepairOrder",
                        principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReconOrder_TenantId_RooftopId_RepairOrderId",
                schema: "inventory",
                table: "ReconOrder",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_DeclinedService_TenantId_RooftopId_InspectionItemId",
                schema: "service",
                table: "DeclinedService",
                columns: new[] { "TenantId", "RooftopId", "InspectionItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_DeclinedService_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "DeclinedService",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_InspectionItem_TenantId_RooftopId_InspectionId",
                schema: "service",
                table: "InspectionItem",
                columns: new[] { "TenantId", "RooftopId", "InspectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_LaborRate_TenantId_RooftopId",
                schema: "service",
                table: "LaborRate",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_LaborRate_TenantId_RooftopId_PayTypeId_Department_EffectiveFrom",
                schema: "service",
                table: "LaborRate",
                columns: new[] { "TenantId", "RooftopId", "PayTypeId", "Department", "EffectiveFrom" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoanerAgreement_TenantId_CustomerId",
                schema: "service",
                table: "LoanerAgreement",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_LoanerAgreement_TenantId_RooftopId_LoanerVehicleId",
                schema: "service",
                table: "LoanerAgreement",
                columns: new[] { "TenantId", "RooftopId", "LoanerVehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_LoanerAgreement_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "LoanerAgreement",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_LoanerVehicle_TenantId_RooftopId",
                schema: "service",
                table: "LoanerVehicle",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_LoanerVehicle_TenantId_RooftopId_FleetNumber",
                schema: "service",
                table: "LoanerVehicle",
                columns: new[] { "TenantId", "RooftopId", "FleetNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoanerVehicle_TenantId_VehicleId",
                schema: "service",
                table: "LoanerVehicle",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_MultiPointInspection_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "MultiPointInspection",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_MultiPointInspection_TenantId_RooftopId_TechnicianId",
                schema: "service",
                table: "MultiPointInspection",
                columns: new[] { "TenantId", "RooftopId", "TechnicianId" });

            migrationBuilder.CreateIndex(
                name: "IX_OpCode_TenantId_RooftopId",
                schema: "service",
                table: "OpCode",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_OpCode_TenantId_RooftopId_Code",
                schema: "service",
                table: "OpCode",
                columns: new[] { "TenantId", "RooftopId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpCode_TenantId_RooftopId_PayTypeId",
                schema: "service",
                table: "OpCode",
                columns: new[] { "TenantId", "RooftopId", "PayTypeId" });

            migrationBuilder.CreateIndex(
                name: "IX_PayType_TenantId_RooftopId",
                schema: "service",
                table: "PayType",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_PayType_TenantId_RooftopId_Code",
                schema: "service",
                table: "PayType",
                columns: new[] { "TenantId", "RooftopId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Recall_Make_CampaignNumber",
                schema: "service",
                table: "Recall",
                columns: new[] { "Make", "CampaignNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_AdvisorId",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "AdvisorId" });

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_CustomerId",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_RooftopId",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_RooftopId_RONumber",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "RooftopId", "RONumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_RooftopId_Status",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RepairOrder_TenantId_VehicleId",
                schema: "service",
                table: "RepairOrder",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROFee_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "ROFee",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLabor_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "ROLabor",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLabor_TenantId_RooftopId_TechnicianId",
                schema: "service",
                table: "ROLabor",
                columns: new[] { "TenantId", "RooftopId", "TechnicianId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLine_TenantId_RepairOrderId_LineNumber",
                schema: "service",
                table: "ROLine",
                columns: new[] { "TenantId", "RepairOrderId", "LineNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ROLine_TenantId_RooftopId_OpCodeId",
                schema: "service",
                table: "ROLine",
                columns: new[] { "TenantId", "RooftopId", "OpCodeId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLine_TenantId_RooftopId_PayTypeId",
                schema: "service",
                table: "ROLine",
                columns: new[] { "TenantId", "RooftopId", "PayTypeId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLine_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "ROLine",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROLine_TenantId_RooftopId_TechnicianId",
                schema: "service",
                table: "ROLine",
                columns: new[] { "TenantId", "RooftopId", "TechnicianId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROPart_TenantId_PartId",
                schema: "service",
                table: "ROPart",
                columns: new[] { "TenantId", "PartId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROPart_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "ROPart",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ROSublet_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "ROSublet",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceAppointment_TenantId_AdvisorId",
                schema: "service",
                table: "ServiceAppointment",
                columns: new[] { "TenantId", "AdvisorId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceAppointment_TenantId_CustomerId",
                schema: "service",
                table: "ServiceAppointment",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceAppointment_TenantId_RooftopId",
                schema: "service",
                table: "ServiceAppointment",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceAppointment_TenantId_RooftopId_ScheduledAt",
                schema: "service",
                table: "ServiceAppointment",
                columns: new[] { "TenantId", "RooftopId", "ScheduledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceAppointment_TenantId_VehicleId",
                schema: "service",
                table: "ServiceAppointment",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceContractClaim_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "ServiceContractClaim",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceReminder_TenantId_CampaignId",
                schema: "service",
                table: "ServiceReminder",
                columns: new[] { "TenantId", "CampaignId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceReminder_TenantId_CustomerId",
                schema: "service",
                table: "ServiceReminder",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceReminder_TenantId_RooftopId",
                schema: "service",
                table: "ServiceReminder",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceReminder_TenantId_RooftopId_Status_DueDate",
                schema: "service",
                table: "ServiceReminder",
                columns: new[] { "TenantId", "RooftopId", "Status", "DueDate" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceReminder_TenantId_VehicleId",
                schema: "service",
                table: "ServiceReminder",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_Technician_TenantId_RooftopId",
                schema: "service",
                table: "Technician",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.CreateIndex(
                name: "IX_Technician_TenantId_RooftopId_UserId",
                schema: "service",
                table: "Technician",
                columns: new[] { "TenantId", "RooftopId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Technician_TenantId_UserId",
                schema: "service",
                table: "Technician",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_TechTimePunch_TenantId_RooftopId_RepairOrderId",
                schema: "service",
                table: "TechTimePunch",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_TechTimePunch_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "TechTimePunch",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_TechTimePunch_TenantId_RooftopId_TechnicianId_ClockOnAt",
                schema: "service",
                table: "TechTimePunch",
                columns: new[] { "TenantId", "RooftopId", "TechnicianId", "ClockOnAt" });

            migrationBuilder.CreateIndex(
                name: "IX_VehicleRecall_RecallId",
                schema: "service",
                table: "VehicleRecall",
                column: "RecallId");

            migrationBuilder.CreateIndex(
                name: "IX_VehicleRecall_TenantId_VehicleId",
                schema: "service",
                table: "VehicleRecall",
                columns: new[] { "TenantId", "VehicleId" });

            migrationBuilder.CreateIndex(
                name: "IX_VehicleRecall_TenantId_VehicleId_RecallId",
                schema: "service",
                table: "VehicleRecall",
                columns: new[] { "TenantId", "VehicleId", "RecallId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WarrantyClaim_TenantId_RooftopId_ROLineId",
                schema: "service",
                table: "WarrantyClaim",
                columns: new[] { "TenantId", "RooftopId", "ROLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_WarrantyClaim_TenantId_RooftopId_Status",
                schema: "service",
                table: "WarrantyClaim",
                columns: new[] { "TenantId", "RooftopId", "Status" });

            migrationBuilder.AddForeignKey(
                name: "FK_ReconOrder_RepairOrder_TenantId_RooftopId_RepairOrderId",
                schema: "inventory",
                table: "ReconOrder",
                columns: new[] { "TenantId", "RooftopId", "RepairOrderId" },
                principalSchema: "service",
                principalTable: "RepairOrder",
                principalColumns: new[] { "TenantId", "RooftopId", "Id" },
                onDelete: ReferentialAction.Restrict);

            var rows = string.Join(", ", Tables.Select(t => $"(N'service', N'{t}', N'{AccessFor(t)}')"));
            migrationBuilder.Sql($"INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES {rows};");
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Policies are schema-bound to their tables, and TableAccess rows must go before the tables do.
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'service';");
            foreach (var table in Tables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'service', N'{table}';");

            migrationBuilder.DropForeignKey(
                name: "FK_ReconOrder_RepairOrder_TenantId_RooftopId_RepairOrderId",
                schema: "inventory",
                table: "ReconOrder");

            migrationBuilder.DropTable(
                name: "DeclinedService",
                schema: "service");

            migrationBuilder.DropTable(
                name: "LaborRate",
                schema: "service");

            migrationBuilder.DropTable(
                name: "LoanerAgreement",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ROFee",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ROLabor",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ROPart",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ROSublet",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ServiceAppointment",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ServiceContractClaim",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ServiceReminder",
                schema: "service");

            migrationBuilder.DropTable(
                name: "TechTimePunch",
                schema: "service");

            migrationBuilder.DropTable(
                name: "VehicleRecall",
                schema: "service");

            migrationBuilder.DropTable(
                name: "WarrantyClaim",
                schema: "service");

            migrationBuilder.DropTable(
                name: "InspectionItem",
                schema: "service");

            migrationBuilder.DropTable(
                name: "LoanerVehicle",
                schema: "service");

            migrationBuilder.DropTable(
                name: "Recall",
                schema: "service");

            migrationBuilder.DropTable(
                name: "ROLine",
                schema: "service");

            migrationBuilder.DropTable(
                name: "MultiPointInspection",
                schema: "service");

            migrationBuilder.DropTable(
                name: "OpCode",
                schema: "service");

            migrationBuilder.DropTable(
                name: "RepairOrder",
                schema: "service");

            migrationBuilder.DropTable(
                name: "Technician",
                schema: "service");

            migrationBuilder.DropTable(
                name: "PayType",
                schema: "service");

            migrationBuilder.DropIndex(
                name: "IX_ReconOrder_TenantId_RooftopId_RepairOrderId",
                schema: "inventory",
                table: "ReconOrder");

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
