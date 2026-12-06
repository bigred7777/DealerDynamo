using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// The tenant-aware job scheduler (Plan 3 Task 2). Frozen <c>007_scheduled_jobs</c>: table platform.ScheduledJob (not mapped in
    /// EF; outside RLS and ProcOnly, like the routing tables), role dp_scheduler, and the manifest rows (TableAccess ProcOnly,
    /// RlsExclusion, ProcAccess for usp_ScheduleJob / usp_CancelJob, which dp_app then gets from usp_ApplyGrants). Repeatables
    /// <c>120_usp_schedule_job</c> (app side) and <c>121_usp_claim_due_jobs</c> (claim/complete/fail/release, with their EXECUTE grants to
    /// dp_scheduler). No model change.
    /// </summary>
    public partial class ScheduledJobs : Migration
    {
        private static readonly string[] Repeatables = ["120_usp_schedule_job", "121_usp_claim_due_jobs"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var batch in SqlScripts.GetBatches("007_scheduled_jobs"))
                migrationBuilder.Sql(batch);
            foreach (var script in Repeatables)
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);
            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'platform' AND ProcName IN (N'usp_ScheduleJob', N'usp_CancelJob');");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_ReleaseJob;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_FailJob;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_CompleteJob;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_ClaimDueJobs;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_CancelJob;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_ScheduleJob;");
            migrationBuilder.Sql("DELETE security.RlsExclusion WHERE SchemaName = N'platform' AND TableName = N'ScheduledJob';");
            migrationBuilder.Sql("DELETE security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'ScheduledJob';");
            migrationBuilder.Sql("DROP TABLE IF EXISTS platform.ScheduledJob;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_scheduler') IS NOT NULL DROP ROLE dp_scheduler;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
