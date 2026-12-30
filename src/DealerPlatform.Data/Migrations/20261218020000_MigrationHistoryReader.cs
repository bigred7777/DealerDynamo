using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// The start-up check of the API and the Workers compares the applied migrations with those of the build, but <c>dp_app</c> may read
    /// neither history table. Repeatable <c>122_usp_list_applied_migrations</c> creates <c>platform.usp_ListAppliedMigrations</c> (both chains,
    /// migration ids only, by ownership chaining), and this migration lists it in <c>security.ProcAccess</c> so <c>usp_ApplyGrants</c> grants
    /// dp_app EXECUTE. In a fresh build the account chain's history table is created later (deferred name resolution). No schema change.
    /// <para>
    /// Its id sorts before <c>PeoplePlaintextRemoved</c> on purpose, like <c>MigratorRunMarker</c>'s: a run that holds rollout step (d) back
    /// still applies it, so a build started after such a run can name the migrations that were held back. A database already past step (d)
    /// gets it from its next run, which applies every pending migration whatever its id.
    /// </para>
    /// </summary>
    public partial class MigrationHistoryReader : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // usp_ApplyGrants rejects a ProcAccess row for a procedure that does not exist: create it first. The grant itself comes from the
            // next usp_ApplyGrants (a later migration's, or the migrator's at the end of every run).
            foreach (var batch in SqlScripts.GetBatches("122_usp_list_applied_migrations"))
                migrationBuilder.Sql(batch);
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'platform', N'usp_ListAppliedMigrations');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'platform' AND ProcName = N'usp_ListAppliedMigrations';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_ListAppliedMigrations;");
        }
    }
}
