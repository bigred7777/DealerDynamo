using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// People data encryption Task 8, rollout step (d): <c>identity.Invite</c> loses its plain <c>Email</c> (and its default) and is rebuilt so the
    /// dropped addresses are not left in its pages. Hand-written: the model lost the property in Task 7. Not one transaction (the online rebuild
    /// must follow the drop's commit): the drop, each part only if still there, with a 30 s lock timeout; then the rebuild, online where the
    /// engine allows it. Both can run again. The migrator applies it together with <c>PeoplePlaintextRemoved</c>. Down restores an empty column
    /// with its default (schema only).
    /// </summary>
    public partial class IdentityInvitePlaintextRemoved : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SET LOCK_TIMEOUT 30000;
                IF OBJECT_ID(N'[identity].DF_Invite_Email', N'D') IS NOT NULL
                    ALTER TABLE [identity].Invite DROP CONSTRAINT DF_Invite_Email;
                IF COL_LENGTH(N'identity.Invite', N'Email') IS NOT NULL
                    ALTER TABLE [identity].Invite DROP COLUMN Email;
                SET LOCK_TIMEOUT -1;
                """);

            // Online where the engine allows it: 3 Enterprise, Developer and Evaluation; 5 Azure SQL Database; 8 Azure SQL Managed Instance.
            migrationBuilder.Sql("""
                IF CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
                BEGIN
                    EXEC (N'ALTER TABLE [identity].Invite REBUILD WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF)));');
                    PRINT N'People data encryption step (d): identity.Invite rebuilt online.';
                END
                ELSE
                BEGIN
                    EXEC (N'ALTER TABLE [identity].Invite REBUILD;');
                    PRINT N'People data encryption step (d): identity.Invite rebuilt offline (this edition has no online rebuild).';
                END
                """, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE [identity].Invite ADD Email nvarchar(320) NOT NULL CONSTRAINT DF_Invite_Email DEFAULT N'';");
        }
    }
}
