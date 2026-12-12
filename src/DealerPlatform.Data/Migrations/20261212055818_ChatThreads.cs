using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Chat plan Task 1. New schema <c>chat</c> under the per-schema tenant policies (Repeatable/003 lists it):
    /// <list type="bullet">
    /// <item><c>chat.Thread</c> (manifest ReadWrite), <c>chat.ThreadMember</c> (ReadWrite) and <c>chat.Message</c> (ReadInsert: never
    /// edited or deleted), each with the four tenant predicates.</item>
    /// <item>Frozen <c>009_chat_support_inbox</c>: <c>chat.SupportInbox</c>, not mapped in EF, outside RLS (security.RlsExclusion) and
    /// ProcOnly, like platform.ScheduledJob. Repeatable <c>830_usp_chat_support_inbox</c>: <c>chat.usp_TouchSupportInbox</c> (security.ProcAccess,
    /// so dp_app) and <c>chat.usp_ListSupportInbox</c> (EXECUTE for dp_platform only, inline beside the procedure; Sql/README.md). Both
    /// reach the table by ownership chaining, no EXECUTE AS.</item>
    /// <item>Permission <c>chat.support</c>, appended to the seed and so in the GeneralManager and GroupAdmin templates, with the backfill
    /// of existing tenants' roles copied from those templates (frozen <c>010_chat_support_backfill</c>, the 008 pattern).</item>
    /// </list>
    /// The migration re-applies Repeatable/003 before rebuilding the policies: on an upgraded database the stored
    /// <c>usp_RebuildTenantPolicies</c> is the one from before <c>chat</c> was listed until DatabaseMigrator re-applies every repeatable,
    /// which happens only after all migrations, so the rebuild below would otherwise throw 50011 for the new tables. Down removes the
    /// backfill, procedures, manifest rows and policies before the tables, then the seed rows, and re-applies grants. It leaves the empty
    /// schema (EF's EnsureSchema has no Down counterpart) and Repeatable/003 at its HEAD text.
    /// </summary>
    public partial class ChatThreads : Migration
    {
        private static readonly string[] TenantTables = ["Thread", "ThreadMember", "Message"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "chat");

            migrationBuilder.CreateTable(
                name: "Thread",
                schema: "chat",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    DirectKey = table.Column<string>(type: "nvarchar(73)", maxLength: 73, nullable: true),
                    LastSeq = table.Column<long>(type: "bigint", nullable: false),
                    LastMessageAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LastDealerSeq = table.Column<long>(type: "bigint", nullable: false),
                    LastStaffSeq = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Thread", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Thread_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_Thread_Kind", "([Kind] = N'Support' AND [DirectKey] IS NULL) OR ([Kind] = N'Direct' AND [DirectKey] IS NOT NULL AND LEN([DirectKey]) = 73)");
                });

            migrationBuilder.CreateTable(
                name: "Message",
                schema: "chat",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    SenderKind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SenderUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StaffSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Body = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    SentAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ClientMessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Message", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_Message_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_Message_Body", "LEN([Body]) >= 1");
                    table.CheckConstraint("CK_Message_Sender", "([SenderKind] = N'User' AND [SenderUserId] IS NOT NULL AND [StaffSubject] IS NULL) OR ([SenderKind] = N'Staff' AND [SenderUserId] IS NULL AND [StaffSubject] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_Message_Thread_TenantId_ThreadId",
                        columns: x => new { x.TenantId, x.ThreadId },
                        principalSchema: "chat",
                        principalTable: "Thread",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Message_User_TenantId_SenderUserId",
                        columns: x => new { x.TenantId, x.SenderUserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ThreadMember",
                schema: "chat",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LastReadSeq = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ThreadMember", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.UniqueConstraint("UX_ThreadMember_Tenant_Id", x => new { x.TenantId, x.Id })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_ThreadMember_Thread_TenantId_ThreadId",
                        columns: x => new { x.TenantId, x.ThreadId },
                        principalSchema: "chat",
                        principalTable: "Thread",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ThreadMember_User_TenantId_UserId",
                        columns: x => new { x.TenantId, x.UserId },
                        principalSchema: "platform",
                        principalTable: "User",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "Permission",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "Description", "UpdatedAt", "UpdatedBy" },
                values: new object[] { new Guid("00000001-5eed-4000-8000-000000000022"), "chat.support", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, "Chat with DealerDynamo support", new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null });

            migrationBuilder.InsertData(
                schema: "platform",
                table: "RoleTemplatePermission",
                columns: new[] { "Id", "CreatedAt", "CreatedBy", "PermissionId", "RoleTemplateId", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { new Guid("00000003-5eed-4000-8000-00000000234a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000022"), new Guid("00000002-5eed-4000-8000-000000000009"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null },
                    { new Guid("00000003-5eed-4000-8000-000000002732"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null, new Guid("00000001-5eed-4000-8000-000000000022"), new Guid("00000002-5eed-4000-8000-00000000000a"), new DateTime(2026, 12, 5, 0, 0, 0, 0, DateTimeKind.Utc), null }
                });

            migrationBuilder.CreateIndex(
                name: "IX_Message_TenantId_SenderUserId",
                schema: "chat",
                table: "Message",
                columns: new[] { "TenantId", "SenderUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_Message_TenantId_ThreadId",
                schema: "chat",
                table: "Message",
                columns: new[] { "TenantId", "ThreadId" });

            migrationBuilder.CreateIndex(
                name: "UX_Message_ClientMessage",
                schema: "chat",
                table: "Message",
                columns: new[] { "TenantId", "ThreadId", "SenderKind", "SenderUserId", "StaffSubject", "ClientMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Message_Thread_Seq",
                schema: "chat",
                table: "Message",
                columns: new[] { "TenantId", "ThreadId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Thread_DirectKey",
                schema: "chat",
                table: "Thread",
                columns: new[] { "TenantId", "DirectKey" },
                unique: true,
                filter: "[DirectKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_Thread_Support",
                schema: "chat",
                table: "Thread",
                column: "TenantId",
                unique: true,
                filter: "[Kind] = N'Support'");

            migrationBuilder.CreateIndex(
                name: "IX_ThreadMember_TenantId_ThreadId",
                schema: "chat",
                table: "ThreadMember",
                columns: new[] { "TenantId", "ThreadId" });

            migrationBuilder.CreateIndex(
                name: "IX_ThreadMember_TenantId_UserId",
                schema: "chat",
                table: "ThreadMember",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "UX_ThreadMember_Thread_User",
                schema: "chat",
                table: "ThreadMember",
                columns: new[] { "TenantId", "ThreadId", "UserId" },
                unique: true);

            migrationBuilder.Sql("""
                INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
                    (N'chat', N'Thread', N'ReadWrite'),
                    (N'chat', N'ThreadMember', N'ReadWrite'),
                    (N'chat', N'Message', N'ReadInsert');
                """);

            foreach (var batch in SqlScripts.GetBatches("009_chat_support_inbox"))
                migrationBuilder.Sql(batch);

            // The stored rebuild procedure may predate schema chat (see the summary): bring it to HEAD before using it.
            foreach (var script in new[] { "003_rebuild_tenant_policies", "830_usp_chat_support_inbox" })
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");

            foreach (var batch in SqlScripts.GetBatches("010_chat_support_backfill"))
                migrationBuilder.Sql(batch);

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Tenants' links to chat.support first: the Permission row below is referenced by them.
            foreach (var batch in SqlScripts.GetBatches("010_chat_support_backfill_down"))
                migrationBuilder.Sql(batch);

            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'chat' AND ProcName = N'usp_TouchSupportInbox';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS chat.usp_ListSupportInbox;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS chat.usp_TouchSupportInbox;");
            migrationBuilder.Sql("DELETE security.RlsExclusion WHERE SchemaName = N'chat' AND TableName = N'SupportInbox';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'chat' AND TableName = N'SupportInbox';");
            migrationBuilder.Sql("DROP TABLE IF EXISTS chat.SupportInbox;");

            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'chat' AND TableName IN (N'Thread', N'ThreadMember', N'Message');");
            foreach (var table in TenantTables)
                migrationBuilder.Sql($"EXEC security.usp_RemoveTableFromPolicies N'chat', N'{table}';");

            migrationBuilder.DropTable(
                name: "Message",
                schema: "chat");

            migrationBuilder.DropTable(
                name: "ThreadMember",
                schema: "chat");

            migrationBuilder.DropTable(
                name: "Thread",
                schema: "chat");

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-00000000234a"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "RoleTemplatePermission",
                keyColumn: "Id",
                keyValue: new Guid("00000003-5eed-4000-8000-000000002732"));

            migrationBuilder.DeleteData(
                schema: "platform",
                table: "Permission",
                keyColumn: "Id",
                keyValue: new Guid("00000001-5eed-4000-8000-000000000022"));

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
