using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReferenceData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                schema: "platform",
                table: "Permission",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "Description", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000001-5eed-4000-8000-000000000001"), "customer.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View customers and their contact points", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000002"), "customer.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Create and edit customers", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000003"), "customer.sensitive.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View sensitive customer data such as driver licence and date of birth", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000004"), "lead.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View leads and opportunities", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000005"), "lead.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Create and work leads and opportunities", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000006"), "lead.assign", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Assign leads and manage the up queue", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000007"), "appointment.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Schedule appointments", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000008"), "inventory.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View inventory", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000009"), "inventory.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Receive and edit inventory", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000a"), "inventory.price", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Change inventory prices and costs", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000b"), "deal.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View deals", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000c"), "deal.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Write up deals", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000d"), "deal.desk", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Desk deals: structure, payments and approvals", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000e"), "deal.book", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Book and contract deals", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000000f"), "fi.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View finance and insurance data", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000010"), "fi.credit.pull", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Pull customer credit", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000011"), "fi.products.sell", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Sell finance and insurance products", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000012"), "ro.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View repair orders", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000013"), "ro.write", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Write and edit repair orders", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000014"), "ro.close", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Close and invoice repair orders", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000015"), "ro.technician", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Clock on and complete repair order lines", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000016"), "parts.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View parts inventory", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000017"), "parts.sell", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Sell parts over the counter", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000018"), "parts.adjust", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Adjust parts stock and prices", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-000000000019"), "gl.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View the general ledger and statements", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001a"), "gl.post", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Post journal entries", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001b"), "gl.period.close", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Close and lock fiscal periods", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001c"), "website.manage", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Manage the dealership website", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001d"), "report.read", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "View reports", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001e"), "user.manage", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Manage users and roles", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000001-5eed-4000-8000-00000000001f"), "tenant.admin", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Administer the tenant: settings, rooftops and subscriptions", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "Plan",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "MonthlyPrice", "Name", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000005-5eed-4000-8000-000000000001"), "crm", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, 499m, "CRM", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000005-5eed-4000-8000-000000000002"), "crm-web", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, 899m, "CRM + Websites", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000005-5eed-4000-8000-000000000003"), "dms", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, 2499m, "Full DMS", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "RoleTemplate",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "Name", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000002-5eed-4000-8000-000000000001"), "Salesperson", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Salesperson", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000002"), "BdcAgent", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "BDC Agent", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000003"), "SalesManager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Sales Manager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000004"), "FiManager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "F&I Manager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000005"), "ServiceAdvisor", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Service Advisor", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000006"), "Technician", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Technician", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000007"), "PartsCounter", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Parts Counter", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000008"), "Office", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Office", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-000000000009"), "GeneralManager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "General Manager", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000002-5eed-4000-8000-00000000000a"), "GroupAdmin", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Group Admin", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.InsertData(
                schema: "web",
                table: "Theme",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "IsActive", "LayoutJson", "Name", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000004-5eed-4000-8000-000000000001"), "classic", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, true, "{\"layout\":\"classic\"}", "Classic", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000004-5eed-4000-8000-000000000002"), "modern", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, true, "{\"layout\":\"modern\"}", "Modern", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "RoleTemplatePermission",
                columns: new[] { "Id", "CreatedAt", "CreatedBy", "PermissionId", "RoleTemplateId", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000003-5eed-4000-8000-0000000003e9"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003ea"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003ec"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000004"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003ed"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000005"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003ef"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003f0"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003f3"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000003f4"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000c"), new Guid("00000002-5eed-4000-8000-000000000001"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d1"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d2"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d4"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000004"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d5"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000005"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d7"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-0000000007d8"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000002"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bb9"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bba"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bbb"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000003"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bbc"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000004"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bbd"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000005"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bbe"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000006"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bbf"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc0"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc1"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000009"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc2"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000a"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc3"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc4"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000c"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc5"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000d"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc6"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000e"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bc7"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000f"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000bd5"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001d"), new Guid("00000002-5eed-4000-8000-000000000003"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fa1"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fa3"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000003"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fa8"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fab"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fae"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000e"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000faf"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000f"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fb0"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000010"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000000fb1"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000011"), new Guid("00000002-5eed-4000-8000-000000000004"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001389"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000138a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000138f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001390"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000139a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000139b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000013"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000139c"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000014"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000139e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-000000000005"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001782"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-000000000006"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001785"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000015"), new Guid("00000002-5eed-4000-8000-000000000006"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001786"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-000000000006"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001b59"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000007"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001b6a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-000000000007"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001b6e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-000000000007"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001b6f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000017"), new Guid("00000002-5eed-4000-8000-000000000007"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001b70"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000018"), new Guid("00000002-5eed-4000-8000-000000000007"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f41"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f4b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f4f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000f"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f52"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f56"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f59"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000019"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f5a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001a"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f5b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001b"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000001f5d"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001d"), new Guid("00000002-5eed-4000-8000-000000000008"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002329"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000003"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232c"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000004"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232d"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000005"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000006"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000232f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002330"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002331"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000009"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002332"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000a"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002333"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002334"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000c"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002335"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000d"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002336"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000e"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002337"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000f"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002338"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000010"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002339"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000011"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000013"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233c"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000014"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233d"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000015"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000233f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000017"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002340"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000018"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002341"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000019"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002342"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001a"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002343"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001b"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002344"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001c"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002345"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001d"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002346"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001e"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002711"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000001"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002712"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000002"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002713"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000003"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002714"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000004"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002715"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000005"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002716"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000006"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002717"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000007"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002718"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000008"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002719"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000009"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000a"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000b"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271c"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000c"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271d"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000d"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000e"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000271f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000000f"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002720"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000010"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002721"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000011"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002722"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000012"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002723"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000013"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002724"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000014"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002725"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000015"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002726"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000016"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002727"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000017"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002728"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000018"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002729"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000019"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001a"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272b"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001b"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272c"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001c"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272d"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001d"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272e"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001e"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-00000000272f"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-00000000001f"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Plan",
                keyColumn: "Id",
                keyValue: new Guid("00000005-5eed-4000-8000-000000000001"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Plan",
                keyColumn: "Id",
                keyValue: new Guid("00000005-5eed-4000-8000-000000000002"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Plan",
                keyColumn: "Id",
                keyValue: new Guid("00000005-5eed-4000-8000-000000000003"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003e9"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003ea"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003ec"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003ed"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003ef"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003f0"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003f3"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000003f4"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d1"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d2"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d4"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d5"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d7"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-0000000007d8"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bb9"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bba"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bbb"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bbc"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bbd"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bbe"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bbf"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc0"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc1"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc2"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc3"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc4"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc5"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc6"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bc7"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000bd5"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fa1"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fa3"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fa8"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fab"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fae"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000faf"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fb0"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000000fb1"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001389"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000138a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000138f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001390"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000139a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000139b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000139c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000139e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001782"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001785"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001786"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001b59"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001b6a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001b6e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001b6f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001b70"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f41"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f4b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f4f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f52"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f56"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f59"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f5a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f5b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000001f5d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002329"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000232f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002330"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002331"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002332"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002333"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002334"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002335"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002336"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002337"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002338"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002339"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000233f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002340"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002341"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002342"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002343"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002344"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002345"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002346"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002711"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002712"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002713"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002714"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002715"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002716"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002717"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002718"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002719"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000271f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002720"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002721"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002722"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002723"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002724"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002725"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002726"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002727"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002728"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002729"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000272f"));

            migrationBuilder.DeleteData(
                schema: "web",
                table: "Theme",
                keyColumn: "Id",
                keyValue: new Guid("00000004-5eed-4000-8000-000000000001"));

            migrationBuilder.DeleteData(
                schema: "web",
                table: "Theme",
                keyColumn: "Id",
                keyValue: new Guid("00000004-5eed-4000-8000-000000000002"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000001"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000002"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000003"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000004"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000005"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000006"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000007"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000008"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000009"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000000f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000010"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000011"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000012"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000013"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000014"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000015"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000016"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000017"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000018"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000019"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001b"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001c"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001d"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001e"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-00000000001f"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000001"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000002"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000003"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000004"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000005"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000006"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000007"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000008"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-000000000009"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplate",
                keyColumn: "Id",
                keyValue: new Guid("00000002-5eed-4000-8000-00000000000a"));
        }
    }
}
