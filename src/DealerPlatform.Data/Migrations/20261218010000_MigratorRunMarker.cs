using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// People data encryption, final review (ruling of 18 Dec 2026): <c>platform.MigratorMarker</c>, where the migrator records, as the very last
    /// action of a run that exits 0 with rollout step (c) applied in full (every repeatable, the policy rebuild and the grants included), that such
    /// a run completed (<c>DealerPlatform.Security.People.PeopleSchemaStartupCheck.CompletedRunMarker</c>). Rollout step (d) is applied only when
    /// the marker was there at the start of a run, and the API and the Workers start only when it is there. No model entity: only the migrator
    /// (admin login) writes it, with plain SQL; <c>dp_app</c> may only read it (manifest <c>ReadOnly</c>), which is all the start-up check needs.
    /// No <c>TenantId</c>: one row per marker for the whole database, outside row-level security.
    /// <para>
    /// Its id sorts before <c>PeoplePlaintextRemoved</c> on purpose: a run that holds step (d) back applies every platform migration before it, so
    /// the table exists by the end of that run. A database where step (d) was applied before this migration existed (a development database of
    /// this branch) gets it from the next run, which applies every pending migration whatever its id.
    /// </para>
    /// </summary>
    public partial class MigratorRunMarker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE platform.MigratorMarker (
                    Name       nvarchar(100) NOT NULL CONSTRAINT PK_MigratorMarker PRIMARY KEY,
                    RecordedAt datetime2(3)  NOT NULL);
                """);
            // dp_app's SELECT comes from the next usp_ApplyGrants (a later migration's, or the migrator's at the end of every run): not run here,
            // so this migration grants and refuses nothing by itself.
            migrationBuilder.Sql("INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES (N'platform', N'MigratorMarker', N'ReadOnly');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'MigratorMarker';");
            migrationBuilder.Sql("DROP TABLE platform.MigratorMarker;");
        }
    }
}
