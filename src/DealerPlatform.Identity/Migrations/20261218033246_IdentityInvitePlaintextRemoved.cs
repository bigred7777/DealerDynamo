using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// People data encryption Task 8, rollout step (d): <c>identity.Invite</c> loses its plain <c>Email</c> (and its default) and is rebuilt so the
    /// dropped addresses are not left in its pages. Hand-written: the model lost the property in Task 7. Not one transaction (the online rebuild
    /// must follow the drop's commit): first a refusal (50164, Task 8 review m2) unless <c>platform.User</c>'s plain <c>Email</c> is already
    /// gone; then the drop, each part only if still there, in one transaction per attempt with a 3 s lock timeout, at most 5 attempts 5 s apart
    /// (a stall of the application's invitation requests of up to 3 s per attempt is possible: the timeout bounds it, it does not prevent it);
    /// then the rebuild, online where the engine allows it. Both can run again. The migrator applies it after <c>PeoplePlaintextRemoved</c>.
    /// Down restores an empty column with its default (schema only).
    /// </summary>
    public partial class IdentityInvitePlaintextRemoved : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Task 8 review m2: a backstop of its own. The platform's step (d) runs first (the migrator applies the platform chain before the
            // account chain, fresh databases included); a runner that takes this chain alone to its head on a database whose platform side is
            // not at step (d) would drop the invitation's address under procedures that may still read it. Then the drop (Task 8 review m3:
            // a 3 s lock timeout per attempt, at most 5 attempts 5 s apart).
            migrationBuilder.Sql("""
                IF COL_LENGTH(N'platform.User', N'Email') IS NOT NULL
                    THROW 50164, N'People data encryption step (d) refused for identity.Invite: platform.User still has its plain Email column (migration PeoplePlaintextRemoved has not run). Run the migrator, which applies it first. Nothing was changed.', 1;
                """ + "\n" + PeopleStepDSql.DropWithRetries("""
                IF OBJECT_ID(N'[identity].DF_Invite_Email', N'D') IS NOT NULL
                    ALTER TABLE [identity].Invite DROP CONSTRAINT DF_Invite_Email;
                IF COL_LENGTH(N'identity.Invite', N'Email') IS NOT NULL
                    ALTER TABLE [identity].Invite DROP COLUMN Email;
                """), suppressTransaction: true);

            migrationBuilder.Sql(PeopleStepDSql.Rebuild("[identity].Invite", "identity.Invite"), suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE [identity].Invite ADD Email nvarchar(320) NOT NULL CONSTRAINT DF_Invite_Email DEFAULT N'';");
        }
    }
}
