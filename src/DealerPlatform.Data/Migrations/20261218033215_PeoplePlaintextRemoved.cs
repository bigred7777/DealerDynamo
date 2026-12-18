using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// People data encryption Task 8, rollout step (d): the plain <c>Email</c> and <c>DisplayName</c> of <c>platform.User</c> are dropped, the old
    /// change-log rows of a person hold markers (<c>013_people_audit_rewrite</c>), and <c>platform.User</c> and <c>platform.AuditLog</c> are
    /// rebuilt so the dropped and replaced values are not left in their pages. Hand-written: the model lost the two properties in Task 7.
    /// <para>
    /// Not one transaction (an online rebuild of a table with large-object columns cannot follow data changes in the same transaction, and the
    /// rewrite commits batch by batch so the application's audit inserts are never held up): (1) in a transaction, refuse (50163) unless the
    /// account migration <c>IdentityInviteFingerprintRequired</c> has run (its <c>012</c> still compares the plain addresses: the migrator runs
    /// the account chain up to it first), then the conversion guard <c>011</c> (50160); (2) the rewrite, batch by batch; (3) in a transaction
    /// with a 30 s lock timeout, the two defaults and the two columns, each only if still there; (4) the rebuilds, online where the engine
    /// allows it. Every step can run again, so a run interrupted anywhere is finished by the next one. The migrator applies this migration only
    /// in a run that starts at rollout step (c), after verifying every person (or when there are no people).
    /// </para>
    /// Down restores empty columns with their defaults (schema only; the values are gone for good).
    /// </summary>
    public partial class PeoplePlaintextRemoved : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF ISNULL(COLUMNPROPERTY(OBJECT_ID(N'[identity].Invite'), N'EmailFingerprint', 'AllowsNull'), 1) <> 0
                    THROW 50163, N'People data encryption step (d) refused: the account migration IdentityInviteFingerprintRequired (which still reads the plain addresses) has not run. Run the migrator, which applies it first. Nothing was changed.', 1;
                """);
            foreach (var batch in SqlScripts.GetBatches("011_people_conversion_guard"))
                migrationBuilder.Sql(batch);

            foreach (var batch in SqlScripts.GetBatches("013_people_audit_rewrite"))
                migrationBuilder.Sql(batch, suppressTransaction: true);

            migrationBuilder.Sql("""
                SET LOCK_TIMEOUT 30000;
                IF OBJECT_ID(N'platform.DF_User_Email', N'D') IS NOT NULL
                    ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_Email;
                IF OBJECT_ID(N'platform.DF_User_DisplayName', N'D') IS NOT NULL
                    ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_DisplayName;
                IF COL_LENGTH(N'platform.User', N'Email') IS NOT NULL
                    ALTER TABLE platform.[User] DROP COLUMN Email;
                IF COL_LENGTH(N'platform.User', N'DisplayName') IS NOT NULL
                    ALTER TABLE platform.[User] DROP COLUMN DisplayName;
                SET LOCK_TIMEOUT -1;
                """);

            // Online where the engine allows it: 3 Enterprise, Developer and Evaluation; 5 Azure SQL Database; 8 Azure SQL Managed Instance.
            migrationBuilder.Sql("""
                IF CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
                BEGIN
                    EXEC (N'ALTER TABLE platform.[User] REBUILD WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF)));');
                    EXEC (N'ALTER TABLE platform.AuditLog REBUILD WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF)));');
                    PRINT N'People data encryption step (d): platform.User and platform.AuditLog rebuilt online.';
                END
                ELSE
                BEGIN
                    EXEC (N'ALTER TABLE platform.[User] REBUILD;');
                    EXEC (N'ALTER TABLE platform.AuditLog REBUILD;');
                    PRINT N'People data encryption step (d): platform.User and platform.AuditLog rebuilt offline (this edition has no online rebuild).';
                END
                """, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD Email nvarchar(320) NOT NULL CONSTRAINT DF_User_Email DEFAULT N'';");
            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD DisplayName nvarchar(100) NOT NULL CONSTRAINT DF_User_DisplayName DEFAULT N'';");
        }
    }
}
