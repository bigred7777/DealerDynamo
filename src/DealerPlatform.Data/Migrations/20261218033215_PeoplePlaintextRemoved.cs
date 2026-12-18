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
    /// the account chain up to it first), then the conversion guard <c>011</c> (50160); (2) the rewrite, batch by batch; (3) read only, the
    /// number of change-log rows of no dealership listed in <c>platform.Tenant</c>, which the rewrite cannot see (Task 8 review m5); (4) the
    /// two defaults and the two columns, each only if still there, in one transaction per attempt with a 3 s lock timeout, at most 5 attempts
    /// 5 s apart (Task 8 review m3: while the drop waits for its lock, the application's requests for the table queue behind it, so a stall of
    /// up to 3 s per attempt is possible; the timeout bounds it, it does not prevent it); (5) and (6) <c>platform.User</c>, then
    /// <c>platform.AuditLog</c>, each rebuilt by a command of its own (Task 8 review m4), online where the engine allows it. Every step can
    /// run again, so a run interrupted anywhere is finished by the next one; a run that fails starts the migration over (EF Core records it
    /// only at its end), the rebuilds included. On a database with people the migrator applies this migration only when the operator passed
    /// <c>--remove-plain-people</c> and the run starts with rollout step (c) applied in full and a completed earlier run recorded, after
    /// verifying every person (final review, 18 Dec 2026); without people, in any run.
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

            // Task 8 review m5: 013 visits the dealerships platform.Tenant lists; a change-log row of a dealership missing from it is hidden by
            // row-level security from every session and so neither rewritten nor counted. Read only: the rows of every listed dealership (each
            // visited with its id in SESSION_CONTEXT) are compared with the table's total from sys.dm_db_partition_stats (not filtered by
            // row-level security), and the difference is printed as a count. The total is read last, so rows written while counting make the
            // number larger, never smaller. Every entity's rows count: the hidden rows cannot be read, so whose they are cannot be told.
            migrationBuilder.Sql(PeopleStepDSql.OutsideEveryDealership, suppressTransaction: true);

            // Task 8 review m3: the drop needs a schema-modification lock on platform.User, and while it waits every later request for the table
            // queues behind it. So each attempt waits at most 3 seconds (a stall of the application's people requests of up to 3 seconds per
            // attempt), then lets go, waits 5 seconds and tries again, at most 5 times; the fifth timeout fails the run (exit code 6, nothing
            // dropped by that attempt) and the next run starts over. Defaults and columns go in one transaction per attempt, each only if
            // still there.
            migrationBuilder.Sql(PeopleStepDSql.DropWithRetries("""
                IF OBJECT_ID(N'platform.DF_User_Email', N'D') IS NOT NULL
                    ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_Email;
                IF OBJECT_ID(N'platform.DF_User_DisplayName', N'D') IS NOT NULL
                    ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_DisplayName;
                IF COL_LENGTH(N'platform.User', N'Email') IS NOT NULL
                    ALTER TABLE platform.[User] DROP COLUMN Email;
                IF COL_LENGTH(N'platform.User', N'DisplayName') IS NOT NULL
                    ALTER TABLE platform.[User] DROP COLUMN DisplayName;
                """), suppressTransaction: true);

            // Task 8 review m4: each rebuild is a command of its own, with its own command timeout and its own low-priority wait.
            migrationBuilder.Sql(PeopleStepDSql.Rebuild("platform.[User]", "platform.User"), suppressTransaction: true);
            migrationBuilder.Sql(PeopleStepDSql.Rebuild("platform.AuditLog", "platform.AuditLog"), suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD Email nvarchar(320) NOT NULL CONSTRAINT DF_User_Email DEFAULT N'';");
            migrationBuilder.Sql("ALTER TABLE platform.[User] ADD DisplayName nvarchar(100) NOT NULL CONSTRAINT DF_User_DisplayName DEFAULT N'';");
        }
    }
}
