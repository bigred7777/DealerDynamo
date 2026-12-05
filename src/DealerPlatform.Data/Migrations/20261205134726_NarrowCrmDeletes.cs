using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class NarrowCrmDeletes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // History the app must not erase: messages, activity log and raw lead payloads are soft-deleted at most.
            migrationBuilder.Sql(Set("ReadWrite", "ReadWriteDelete"));
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Set("ReadWriteDelete", "ReadWrite"));
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        private static string Set(string to, string from) =>
            $"UPDATE security.TableAccess SET AppAccess = N'{to}' WHERE SchemaName = N'crm' AND AppAccess = N'{from}' AND TableName IN (N'Message', N'Activity', N'LeadRawPayload');";
    }
}
