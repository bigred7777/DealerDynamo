using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Migrator;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using static DealerPlatform.Data.Tests.Scripts.PeopleUpgradeTests;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// People data encryption, final review (ruling of 18 Dec 2026; Task 9 review I1, final review B I2 to I4, M1, M5): on a database with people,
/// rollout step (d) is applied only when, at the START of the run, the operator passed <c>--remove-plain-people</c>, an earlier run that exited
/// 0 with step (c) applied in full recorded its completion marker, step (c) is applied in full, and the verification with the key is clean.
/// Without the switch every run (a retry, <c>--create-operator</c>, <c>--seed-dev</c>) holds step (d) back and names the switch. Each test has a
/// database of its own, restored from the step (a) template. Made-up example.com values.
/// </summary>
[Collection("sql")]
public sealed class StepDGateTests(SqlServerFixture sql)
{
    private const string OperatorPassword = "Correct-Horse-9-Battery";

    private static async Task<bool> PlainColumnExistsAsync(ScratchDatabase db) =>
        await Db.ScalarAsync(db.ConnectionString, "SELECT COL_LENGTH(N'platform.User', N'Email')") is not null;

    private static async Task<int> StepCAllowsNullAsync(ScratchDatabase db) =>
        (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull')"))!;

    private static async Task<int> MarkerAsync(ScratchDatabase db) =>
        (int)(await Db.QueryAsync(db.ConnectionString, PeopleSchemaStartupCheck.CompletedRunMarkerProbe)).Single()[0]!;

    private static async Task<int> SupersededProbeAsync(ScratchDatabase db) =>
        (int)(await Db.QueryAsync(db.ConnectionString, PeopleSchemaStartupCheck.SupersededProcedureProbe)).Single()[0]!;

    /// <summary>What the API's and the Workers' start-up check says of the database (null: they start).</summary>
    private static async Task<string?> StartUpProblemAsync(ScratchDatabase db)
    {
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options,
            new NullTenantContext());
        return await PeopleSchemaStartupCheck.StepCProblemAsync(context, default);
    }

    /// <summary>A database at step (b): one converted person, step (c) still to come, no completion marker.</summary>
    private async Task<ScratchDatabase> AtStepBAsync()
    {
        var db = await DatabaseAsync(sql);
        await using var people = People(db);
        await ConvertedAsync(db, people, await TenantAsync(db), "avery.sample@example.com", "Avery Sample");
        return db;
    }

    /// <summary>
    /// The ruling's main case: without the switch, every run applies everything up to step (c), holds step (d) back, names the switch and exits
    /// 0; so do <c>--create-operator</c> and <c>--seed-dev</c>, which migrate first. With the switch, the next run applies step (d).
    /// </summary>
    [Fact]
    public async Task Without_the_switch_no_run_applies_step_d_not_even_create_operator_or_seed_dev()
    {
        await using var db = await AtStepBAsync();
        var environment = TestPeople.MigratorEnvironment(
            (MigratorCli.OperatorPasswordVariable, OperatorPassword), (MigratorCli.AllowDevSeedVariable, "1"));

        var first = await MigratorAsDeployedAsync(db, environment);
        Assert.True(first.Exit == 0, first.Output + first.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: false, stepCCompleteAtStart: false), first.Output, StringComparison.Ordinal);
        Assert.Contains("--remove-plain-people", DatabaseMigrator.HeldBackLine(false, false), StringComparison.Ordinal);
        // True in both orders of the runbook (section 5): an earlier build serves meanwhile, or every instance is stopped.
        foreach (var complete in new[] { false, true })
            Assert.Contains("no build that reads the plain columns runs on any instance (one that needs none serves, or every instance is stopped)",
                DatabaseMigrator.HeldBackLine(switchGiven: false, complete), StringComparison.Ordinal);
        Assert.Equal(0, await StepCAllowsNullAsync(db));
        Assert.Equal(1, await MarkerAsync(db));
        Assert.Null(await StartUpProblemAsync(db));
        // The reader of the start-up check sorts before step (d), so this run installed and granted it: a build started now can name what is missing.
        var listed = (await Db.QueryAsync(db.ConnectionString, "EXEC platform.usp_ListAppliedMigrations"))
            .Where(r => (string)r[0]! == "Platform").Select(r => (string)r[1]!).ToList();
        Assert.NotEmpty(listed);
        Assert.Empty(listed.Intersect(StepDAndLater()));
        Assert.Equal(1, await Db.ScalarAsync(db.ConnectionString, """
            SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app')
              AND major_id = OBJECT_ID(N'platform.usp_ListAppliedMigrations') AND state = 'G' AND permission_name = 'EXECUTE'
            """));

        var runs = new[]
        {
            await MigratorAsDeployedAsync(db, environment),
            await MigratorAsDeployedAsync(db, environment, "--create-operator", "gate.operator@example.com"),
            await MigratorAsDeployedAsync(db, environment, "--seed-dev"),
        };
        foreach (var run in runs)
        {
            Assert.True(run.Exit == 0, run.Output + run.Error);
            Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: false, stepCCompleteAtStart: true), run.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("People verification", run.Output, StringComparison.Ordinal);
            Assert.True(await PlainColumnExistsAsync(db));
            Assert.Equal(StepDAndLater(), await PendingAsync(db));
            // CRM daily work Task 5: a migration after step (d) (the conversation index) waits with it.
            Assert.Contains(await PendingAsync(db), m => m.EndsWith("_ConversationRooftopIndex", StringComparison.Ordinal));
            AssertNoPersonalData(run.Output + run.Error);
        }

        Assert.Contains("Operator account created.", runs[1].Output, StringComparison.Ordinal);
        Assert.Contains("Dev data seeded.", runs[2].Output, StringComparison.Ordinal);

        // The same commands with the switch: --create-operator obeys the same gate, and the run applies step (d).
        var withSwitch = await MigratorAsDeployedAsync(db, environment, "--create-operator", "gate.second@example.com", DatabaseMigrator.RemovePlainPeopleSwitch);
        Assert.True(withSwitch.Exit == 0, withSwitch.Output + withSwitch.Error);
        Assert.Contains("People verification: clean.", withSwitch.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("were not applied", withSwitch.Output, StringComparison.Ordinal);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
        Assert.Null(await StartUpProblemAsync(db));
    }

    /// <summary>
    /// Task 9 review I1: a run that applies step (c) and dies after its repeatable 108 (here the grants refuse: 50073) leaves step (c) applied
    /// and the superseded procedure refusing, but no completion marker. No retry applies step (d) before a run completes, with or without the
    /// switch; the start-up check refuses meanwhile.
    /// </summary>
    [Fact]
    public async Task A_run_that_dies_after_its_repeatables_lets_no_retry_apply_step_d_before_a_run_completes()
    {
        await using var db = await AtStepBAsync();
        // The account chain up to step (a), as the build before step (c) left it: its migrations re-apply the grants, so a refusal there would
        // stop the run before its repeatables.
        await using (var accounts = new DealerPlatform.Identity.AccountsDbContext(
                         new DbContextOptionsBuilder<DealerPlatform.Identity.AccountsDbContext>().UseSqlServer(db.ConnectionString).Options))
            await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(accounts)
                .MigrateAsync("20261214152831_IdentityInviteFingerprint");
        await Db.ExecAsync(db.ConnectionString, "GRANT SELECT ON platform.Tenant TO dp_scheduler;"); // usp_ApplyGrants refuses: 50073

        var died = await MigratorWithStepDAsync(db);

        Assert.True(died.Exit == 6, died.Output + died.Error);
        Assert.Contains("SQL error 50073", died.Error, StringComparison.Ordinal);
        Assert.Equal(0, await StepCAllowsNullAsync(db)); // step (c) applied
        Assert.Equal(50162, await SupersededProbeAsync(db)); // and its repeatable 108
        Assert.Equal(0, await MarkerAsync(db)); // but the run did not complete
        Assert.NotNull(await StartUpProblemAsync(db));

        foreach (var retry in new[] { await MigratorWithStepDAsync(db), await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment()) })
        {
            Assert.True(retry.Exit == 6, retry.Output + retry.Error);
            Assert.DoesNotContain("People verification", retry.Output, StringComparison.Ordinal);
            Assert.True(await PlainColumnExistsAsync(db));
            Assert.Equal(0, await MarkerAsync(db));
            AssertNoPersonalData(retry.Output + retry.Error);
        }

        await Db.ExecAsync(db.ConnectionString, "REVOKE SELECT ON platform.Tenant FROM dp_scheduler;");
        var completed = await MigratorWithStepDAsync(db);
        Assert.True(completed.Exit == 0, completed.Output + completed.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: true, stepCCompleteAtStart: false), completed.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(1, await MarkerAsync(db));
        Assert.Null(await StartUpProblemAsync(db));

        var stepD = await MigratorWithStepDAsync(db);
        Assert.True(stepD.Exit == 0, stepD.Output + stepD.Error);
        Assert.False(await PlainColumnExistsAsync(db));
    }

    /// <summary>The switch alone is not enough: with step (c) applied in full but no completion marker, the run holds step (d) back and records it.</summary>
    [Fact]
    public async Task The_switch_without_a_completion_marker_holds_step_d_back()
    {
        await using var db = await AtStepBAsync();
        Assert.Equal(0, (await MigratorAsync(db)).Exit); // step (c), held back by the test seam; records the marker
        await Db.ExecAsync(db.ConnectionString, "DELETE platform.MigratorMarker;");
        Assert.Equal(50162, await SupersededProbeAsync(db));

        var run = await MigratorWithStepDAsync(db);

        Assert.True(run.Exit == 0, run.Output + run.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: true, stepCCompleteAtStart: false), run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("People verification", run.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(1, await MarkerAsync(db));
    }

    /// <summary>The marker alone is not enough either: a completed step (c) run recorded, no switch: held back, the line names the switch.</summary>
    [Fact]
    public async Task A_completion_marker_without_the_switch_holds_step_d_back()
    {
        await using var db = await AtStepBAsync();
        Assert.Equal(0, (await MigratorAsync(db)).Exit);
        Assert.Equal(1, await MarkerAsync(db));

        var run = await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment());

        Assert.True(run.Exit == 0, run.Output + run.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: false, stepCCompleteAtStart: true), run.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
    }

    /// <summary>A database with no people goes straight through without the switch (fresh and test databases), and records the marker.</summary>
    [Fact]
    public async Task A_database_without_people_reaches_step_d_without_the_switch()
    {
        await using var db = await DatabaseAsync(sql);
        await TenantAsync(db);

        var run = await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment());

        Assert.True(run.Exit == 0, run.Output + run.Error);
        Assert.DoesNotContain("were not applied", run.Output, StringComparison.Ordinal);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
        Assert.Equal(1, await MarkerAsync(db));
        Assert.Null(await StartUpProblemAsync(db));
    }

    /// <summary>
    /// Final review B I4: EF Core migrating to a target reverts every applied migration whose id sorts after it. The migrator refuses instead
    /// (exit 6, the migration ids only) before anything changes.
    /// </summary>
    [Fact]
    public async Task The_migrator_never_migrates_to_a_target_below_an_applied_migration()
    {
        await using var db = await AtStepBAsync();
        await Db.ExecAsync(db.ConnectionString, "INSERT dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (N'29991231000000_LaterMigration', N'10.0.0');");
        var pending = await PendingAsync(db);

        var run = await MigratorWithStepDAsync(db);

        Assert.True(run.Exit == 6, run.Output + run.Error);
        Assert.Contains($"Refusing to migrate to {DatabaseMigrator.PeopleEncryptedRequiredMigration}: migration 29991231000000_LaterMigration sorts after it",
            run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated.", run.Output, StringComparison.Ordinal);
        Assert.Equal(1, await StepCAllowsNullAsync(db)); // step (c) not applied
        Assert.Equal(pending, await PendingAsync(db));
    }

    /// <summary>
    /// Final review B M1: a person of a dealership missing from platform.Tenant is hidden from the backfill, guard 011 and the verification by
    /// row-level security. The verification counts such people from the table's total and is not clean, so step (d) is refused (exit 5).
    /// </summary>
    [Fact]
    public async Task People_of_no_listed_dealership_make_the_verification_fail_and_hold_step_d()
    {
        await using var db = await AtStepBAsync();
        Assert.Equal(0, (await MigratorAsync(db)).Exit);
        await using (var people = People(db))
            await ConvertedAsync(db, people, Guid.NewGuid(), "casey.sample@example.com", "Casey Sample"); // no platform.Tenant row

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.True(verify.Exit == 5, verify.Output + verify.Error);
        Assert.Contains("People of no dealership in platform.Tenant (row-level security hides them from every session, so nothing here checked them): 1.",
            verify.Output, StringComparison.Ordinal);
        Assert.Contains("People verification: FAILED.", verify.Output, StringComparison.Ordinal);

        var stepD = await MigratorWithStepDAsync(db);
        Assert.True(stepD.Exit == 5, stepD.Output + stepD.Error);
        Assert.True(await PlainColumnExistsAsync(db));
        AssertNoPersonalData(verify.Output + verify.Error + stepD.Output + stepD.Error);
    }

    /// <summary>
    /// Final re-review N1: when EVERY person belongs to a dealership missing from <c>platform.Tenant</c> (row-level security hides them all), the
    /// database still has people: a plain run applies step (c) and holds step (d) back, and the run with the switch that follows is refused by
    /// the verification (exit 5), nothing changed. Before the fix the plain run applied step (d) with no switch, marker or verification.
    /// </summary>
    [Fact]
    public async Task People_all_of_unlisted_dealerships_still_count_as_people_and_step_d_is_refused()
    {
        await using var db = await DatabaseAsync(sql);
        await TenantAsync(db); // a listed dealership with nobody
        await using (var people = People(db))
            await ConvertedAsync(db, people, Guid.NewGuid(), "casey.sample@example.com", "Casey Sample"); // no platform.Tenant row

        var plain = await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment());
        Assert.True(plain.Exit == 0, plain.Output + plain.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: false, stepCCompleteAtStart: false), plain.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(0, await StepCAllowsNullAsync(db));
        Assert.Equal(1, await MarkerAsync(db));

        var stepD = await MigratorWithStepDAsync(db);
        Assert.True(stepD.Exit == 5, stepD.Output + stepD.Error);
        Assert.Contains("People of no dealership in platform.Tenant (row-level security hides them from every session, so nothing here checked them): 1.",
            stepD.Output, StringComparison.Ordinal);
        Assert.Contains("People verification: FAILED.", stepD.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Contains(DatabaseMigrator.PeoplePlaintextRemovedMigration, await PendingAsync(db));
        AssertNoPersonalData(plain.Output + plain.Error + stepD.Output + stepD.Error);
    }

    /// <summary>
    /// Final review B M5: what follows a complete migration (the dev seed, the operator account, the completion marker) is reported like the
    /// migration, by type and SQL error number, never by message (exit 6, no marker). Here the marker's insert is refused by a trigger whose
    /// message quotes an address.
    /// </summary>
    [Fact]
    public async Task A_failure_after_the_migration_is_reported_by_type_only()
    {
        await using var db = await DatabaseAsync(sql);
        await TenantAsync(db);
        Assert.Equal(0, (await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment())).Exit);
        await Db.ExecAsync(db.ConnectionString, "DELETE platform.MigratorMarker;");
        await Db.ExecAsync(db.ConnectionString, """
            CREATE TRIGGER platform.TR_MigratorMarker_Refuse ON platform.MigratorMarker AFTER INSERT AS
            THROW 50999, N'refused for leak.sample@example.com', 1;
            """);

        var run = await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment());

        Assert.True(run.Exit == 6, run.Output + run.Error);
        Assert.Contains("Database migrated.", run.Output, StringComparison.Ordinal);
        Assert.Contains("Failed after the database was migrated in full: Microsoft.Data.SqlClient.SqlException (SQL error 50999).", run.Error,
            StringComparison.Ordinal);
        AssertNoPersonalData(run.Output + run.Error);
        Assert.Equal(0, await MarkerAsync(db));
    }
}
