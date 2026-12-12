using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Chat plan Task 1, fix round 1. <c>CK_Thread_Kind</c> on <c>chat.Thread</c> now accepts a direct thread's key only in the canonical form
    /// <c>ChatThread.DirectKeyFor</c> builds: 73 characters (DATALENGTH, so trailing spaces count), a colon at position 37, both halves
    /// valid uniqueidentifiers, all lowercase, and the first half strictly lower than the second under <c>Latin1_General_BIN2</c> (the
    /// same order as ordinal string comparison; strict, so no user is paired with themselves). So <c>UX_Thread_DirectKey</c> really holds
    /// one thread per pair, whoever writes the row. The support thread is unchanged (no key). No grant or policy change: the constraint
    /// is replaced in place (dropped and re-added, which validates existing rows). Down restores the ChatThreads definition.
    /// </summary>
    public partial class ChatDirectKeyCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Thread_Kind",
                schema: "chat",
                table: "Thread");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Thread_Kind",
                schema: "chat",
                table: "Thread",
                sql: "([Kind] = N'Support' AND [DirectKey] IS NULL) OR ([Kind] = N'Direct' AND [DirectKey] IS NOT NULL AND DATALENGTH([DirectKey]) = 146 AND SUBSTRING([DirectKey], 37, 1) = N':' AND TRY_CONVERT(uniqueidentifier, LEFT([DirectKey], 36)) IS NOT NULL AND TRY_CONVERT(uniqueidentifier, RIGHT([DirectKey], 36)) IS NOT NULL AND [DirectKey] COLLATE Latin1_General_BIN2 = LOWER([DirectKey]) COLLATE Latin1_General_BIN2 AND LEFT([DirectKey], 36) COLLATE Latin1_General_BIN2 < RIGHT([DirectKey], 36) COLLATE Latin1_General_BIN2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Thread_Kind",
                schema: "chat",
                table: "Thread");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Thread_Kind",
                schema: "chat",
                table: "Thread",
                sql: "([Kind] = N'Support' AND [DirectKey] IS NULL) OR ([Kind] = N'Direct' AND [DirectKey] IS NOT NULL AND LEN([DirectKey]) = 73)");
        }
    }
}
