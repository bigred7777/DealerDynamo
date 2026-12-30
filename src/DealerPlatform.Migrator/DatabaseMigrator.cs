using DealerPlatform.Data;
using DealerPlatform.Data.Sql;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DealerPlatform.Migrator;

public static class DatabaseMigrator
{
    /// <summary>
    /// Applies pending migrations (<see cref="PlatformDbContext"/>'s, then <see cref="AccountsDbContext"/>'s, which use the
    /// <c>security</c> manifests the platform migrations create), re-applies every repeatable script (procedures and triggers, <c>CREATE OR ALTER</c>, in
    /// <see cref="SqlScripts.RepeatableNames"/> order) so the database runs the HEAD definitions whatever migration created them,
    /// then re-converges RLS policies and dp_app grants. Every step is idempotent, so this is safe on every deploy and repairs
    /// drift (an altered procedure, a disabled policy, a stray grant). Production deploys are roll-forward only (Sql/README.md).
    /// <para>
    /// Grants: dp_app's come only from the <c>security</c> manifests (<c>usp_ApplyGrants</c>, last). The other runtime roles' EXECUTE
    /// grants sit beside their procedures in the repeatables, so re-applying them here restores a revoked one: dp_platform (operator
    /// procedures), dp_identity (<c>usp_AcceptInviteLink</c>, <c>usp_AcceptInviteLinkV2</c>) and dp_scheduler (<c>usp_ClaimDueJobs</c>, <c>usp_CompleteJob</c>,
    /// <c>usp_FailJob</c>, <c>usp_ReleaseJob</c>, Repeatable/121). <c>usp_ApplyGrants</c> then refuses (and so fails the deploy) if
    /// dp_scheduler holds anything beyond those four (50073), or any runtime role is in another role (50027) or owns a schema (50028).
    /// </para>
    /// <para>
    /// People data encryption Task 6 (decision D6): between <c>PeopleEncryptedColumns</c> and the rest, the migrator converts every existing
    /// person (<see cref="PeopleBackfill"/>). Order: (1) before anything changes, whether anyone needs converting
    /// (<see cref="PeopleBackfill.IsNeededAsync"/>) and, when key settings are given, whether Unicode normalisation composes, the key-encryption
    /// key is usable and existing dealership keys unwrap; (2) the platform migrations up to and including <c>PeopleEncryptedColumns</c>, only
    /// when it is pending (a target behind the database would migrate down); (3) the backfill, whenever the key can be used (it also repairs
    /// converted rows that drifted from the plain values); (4) the remaining platform migrations, the account migrations, repeatables,
    /// policies and grants. The backfill's result is returned (null when it did not run). The key is needed only when someone needs
    /// converting: with nobody to convert and no key settings (<paramref name="getEnvironmentVariable"/> null), nothing about people is done;
    /// with settings that cannot be used, one line says the drift check was skipped.
    /// </para>
    /// <para>
    /// People data encryption Task 7 (rollout step (c), ruling of 17 Dec 2026): when the backfill leaves anyone unconverted while
    /// <c>PeopleEncryptedRequired</c> is pending, the run stops right after the backfill with <see cref="PeopleBackfill.StepCRefusedException"/>:
    /// nothing of step (c) and nothing after it (no account migrations, no repeatables, no policies, no grants) is applied, so the build still
    /// running against this database keeps its procedures. The migration's own guard (error 50160) stays as the backstop. Once step (c) is
    /// applied (<see cref="PeopleBackfill.StepCAppliedAsync"/>) no people work is done at all and no key is needed.
    /// </para>
    /// <para>
    /// Task 7 review I1: before anything changes, while <c>IdentityInviteFingerprintRequired</c> is pending, invitations that step (c) could
    /// never resolve stop the run (<see cref="PeopleBackfill.InvitationsUnresolvableException"/>, exit code 5): the platform half of step (c)
    /// must not commit when the account half is bound to fail. The migrations run on a connection that shows our scripts' counts
    /// (<see cref="MigrationConnection"/>).
    /// </para>
    /// <para>
    /// People data encryption Task 8 (rulings Q1 to Q3 of 17 Dec 2026): both chains go to step (c) first (platform to
    /// <c>PeopleEncryptedRequired</c>, then accounts to <c>IdentityInviteFingerprintRequired</c>, whose 012 still compares the plain addresses),
    /// and only then to their heads, where rollout step (d) (<c>PeoplePlaintextRemoved</c>, <c>IdentityInvitePlaintextRemoved</c>) drops the
    /// plain columns.
    /// </para>
    /// <para>
    /// Final review (ruling of 18 Dec 2026, superseding "the next run applies step (d)"): on a database with people, step (d) is applied only when
    /// all of these hold at the START of the run: (1) the operator passed <see cref="RemovePlainPeopleSwitch"/>; (2) the completion marker is
    /// recorded (<see cref="RecordCompletedRunAsync"/>: the very last action of an earlier run that exited 0 with step (c) applied in full);
    /// (3) step (c) is applied in full (the platform migration, the account migration, and the superseded <c>usp_CreateInvite</c> answering
    /// 50162); (4) the read-only verification of every person with the key is clean (<see cref="PeopleBackfill.StepDKeyUnusableException"/>,
    /// exit code 4; <see cref="PeopleBackfill.StepDRefusedException"/>, exit code 5; nothing changed in either case). Otherwise the run applies
    /// everything up to step (c), holds step (d) and every later migration of both chains back (B M4: a later migration's author must know),
    /// prints one line naming the switch, and succeeds. Without any person (a fresh database) everything is applied in one run, no switch needed.
    /// The run that applies step (c) must have run the drift pass (B I2: <see cref="PeopleBackfill.StepCKeyUnusableException"/>, exit code 4,
    /// when the key cannot be used). The migrator never migrates to a target below an applied migration (B I4:
    /// <see cref="MigrationTargetBelowAppliedException"/>), so no Down ever runs from it.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">People need converting and <paramref name="getEnvironmentVariable"/> is null.</exception>
    /// <exception cref="PeopleBackfill.KeyUnusableException">People need converting and the key-encryption key, the existing keys or Unicode
    /// normalisation cannot be used. Nothing was changed.</exception>
    /// <exception cref="PeopleBackfill.StepDKeyUnusableException">Step (d) is due and its verification cannot use the key: nothing changed.</exception>
    /// <exception cref="PeopleBackfill.StepDRefusedException">Step (d) is due and the verification is not clean: nothing changed.</exception>
    /// <exception cref="PeopleBackfill.InvitationsUnresolvableException">Invitations step (c) could never resolve: nothing was changed.</exception>
    /// <exception cref="PeopleBackfill.StepCRefusedException">The backfill left people unconverted and step (c) is pending: the run stopped
    /// after the backfill.</exception>
    /// <exception cref="PeopleBackfill.StepCKeyUnusableException">Step (c) is to come, people exist and the key cannot be used: nothing changed.</exception>
    /// <exception cref="MigrationTargetBelowAppliedException">A target of this run sorts below an applied migration: nothing changed.</exception>
    public static async Task<PeopleBackfill.Result?> MigrateAsync(string adminConnectionString, Func<string, string?>? getEnvironmentVariable = null,
        TextWriter? output = null, CancellationToken ct = default)
    {
        var result = await MigrateAsync(adminConnectionString, getEnvironmentVariable, output, ct, compose: null, wrapKek: null, holdStepD: false,
            removePlainPeople: false, commandTimeoutSeconds: CommandTimeoutSeconds(getEnvironmentVariable)
                                                             ?? throw new ArgumentException($"{CommandTimeoutVariable} must be a whole number of seconds (0: no limit).",
                                                                 nameof(getEnvironmentVariable)));
        await RecordCompletedRunAsync(adminConnectionString, ct);
        return result;
    }

    /// <summary>The migration that adds the encrypted people columns: the backfill runs right after it.</summary>
    public const string PeopleEncryptedColumnsMigration = "20261214152801_PeopleEncryptedColumns";

    /// <summary>Rollout step (c): the people columns become required (guarded). Not applied while the backfill leaves anyone unconverted.</summary>
    public const string PeopleEncryptedRequiredMigration = "20261217232834_PeopleEncryptedRequired";

    /// <summary>The command-line switch that lets a run apply rollout step (d) on a database with people (final review, ruling of 18 Dec 2026).</summary>
    public const string RemovePlainPeopleSwitch = "--remove-plain-people";

    /// <inheritdoc cref="MigrateAsync(string, Func{string, string?}?, TextWriter?, CancellationToken)"/>
    /// <param name="compose">Test seam: Unicode normalisation as this runtime does it (see <see cref="PeopleSetup.UnicodeNormalizationProblem"/>).</param>
    /// <param name="wrapKek">Test seam: wraps the key-encryption key provider (a key vault that goes away mid-run).</param>
    /// <param name="holdStepD">Test seam (Task 8 ruling Q5): hold rollout step (d) back whatever the database, so the tests of steps (b) and (c)
    /// can run the migrator again on a database that keeps its plain columns. Internal only: no setting, variable or switch reaches it.</param>
    /// <param name="removePlainPeople">The operator passed <see cref="RemovePlainPeopleSwitch"/>: the first of the four conditions of step (d).</param>
    /// <param name="commandTimeoutSeconds">The migrations' statement timeout (<see cref="CommandTimeoutVariable"/>; 0: none).</param>
    internal static async Task<PeopleBackfill.Result?> MigrateAsync(string adminConnectionString, Func<string, string?>? getEnvironmentVariable,
        TextWriter? output, CancellationToken ct, Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek,
        bool holdStepD, bool removePlainPeople, int commandTimeoutSeconds)
    {
        output ??= TextWriter.Null;
        // Final review B I4: EF Core migrating to a target reverts every applied migration whose id sorts after it (its Down runs). Before anything
        // changes, refuse when any target this run may migrate to is below an applied migration of the same chain (exit 6, nothing changed).
        List<string> platformMigrations, platformApplied, accountMigrations, accountApplied;
        await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(adminConnectionString).Options,
                         new NullTenantContext()))
        {
            platformMigrations = db.Database.GetMigrations().ToList();
            platformApplied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        }

        await using (var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(adminConnectionString).Options))
        {
            accountMigrations = accounts.Database.GetMigrations().ToList();
            accountApplied = (await accounts.Database.GetAppliedMigrationsAsync(ct)).ToList();
        }

        var platformPending = platformMigrations.Except(platformApplied, StringComparer.Ordinal).ToList();
        var accountPending = accountMigrations.Except(accountApplied, StringComparer.Ordinal).ToList();
        // The last migration of each chain before its step (d): what a run that holds step (d) back migrates to.
        var platformHeldTarget = Before(platformMigrations, PeoplePlaintextRemovedMigration);
        var accountHeldTarget = Before(accountMigrations, IdentityInvitePlaintextRemovedMigration);
        // The held target is migrated to only while step (d) is pending (a database where it is applied takes every pending migration untargeted).
        RefuseTargetBelowApplied(platformApplied, platformPending, PeopleEncryptedColumnsMigration, PeopleEncryptedRequiredMigration,
            platformPending.Contains(PeoplePlaintextRemovedMigration) ? platformHeldTarget : null);
        RefuseTargetBelowApplied(accountApplied, accountPending, IdentityInviteFingerprintRequiredMigration, accountHeldTarget);

        // Task 7 review I1: before anything changes, while the invitation half of step (c) is to come, the invitations it could neither fill nor
        // delete stop the run (exit code 5): otherwise the platform half would commit and the account half fail on every run.
        var accountsStepCPending = accountPending.Contains(IdentityInviteFingerprintRequiredMigration);
        if (accountsStepCPending
            && await PeopleBackfill.UnresolvableInvitationsAsync(adminConnectionString, ct) is { Total: > 0 } unresolvable)
            throw new PeopleBackfill.InvitationsUnresolvableException(unresolvable);

        var needed = await PeopleBackfill.IsNeededAsync(adminConnectionString, ct);
        var anyPerson = await PeopleBackfill.AnyPersonAsync(adminConnectionString, ct);
        bool stepC, startedAtStepC, markerAtStart;
        await using (var conn = new SqlConnection(adminConnectionString))
        {
            await conn.OpenAsync(ct);
            stepC = await PeopleBackfill.StepCAppliedAsync(conn, ct);
            // Task 8 review I1: step (c) is three pieces committed one after the other (the platform migration, the account migration with
            // 012, the repeatables). The run "starts at step (c)" only when all three are in place at its start.
            startedAtStepC = stepC && !accountsStepCPending && await SupersededProcedureRefusesAsync(conn, ct);
            // Final review (Task 9 review I1, B I3): and only when an earlier run that exited 0 with step (c) applied in full recorded so, as its
            // very last action (a run that died after the repeatable 108, in a later repeatable, the policy rebuild or the grants, did not).
            markerAtStart = await CompletedRunMarkerAsync(conn, ct);
        }

        // Rollout step (d) removes the plain columns for good. On a database with people it is applied only when, at the start of the run, all of
        // these hold: (1) the operator passed --remove-plain-people; (2) the completion marker of an earlier run is recorded; (3) step (c) is
        // applied in full (above); (4) the read-only verification of every person with the key is clean (exit 4 without a usable key, exit 5
        // when not clean, nothing changed either way). Otherwise the run applies everything up to step (c), holds step (d) and every later
        // migration of both chains back, and prints one line naming the switch. With no person at all (a fresh database) nothing is at stake.
        var stepDPending = platformPending.Contains(PeoplePlaintextRemovedMigration);
        var stepDAtStake = stepDPending && anyPerson;
        var holdD = stepDAtStake && (holdStepD || !removePlainPeople || !markerAtStart || !startedAtStepC);
        if (stepDAtStake && !holdD)
            await VerifyBeforeStepDAsync(adminConnectionString, getEnvironmentVariable, output, compose, wrapKek, ct);

        // Final review B I2: the run that applies step (c) must be one whose drift pass ran (converted rows that an older build renamed in the plain
        // column only are repaired by it; after step (c) the plain columns are never read again). So with people present and step (c) to come,
        // a key that cannot be used refuses the run (exit 4) before anything changes, as it does when someone needs converting.
        var stepCAtStake = !stepC && anyPerson;
        MigratorPeople? people = null;
        try
        {
            if (stepC)
            {
                // Rollout step (c) is applied: nobody can be unconverted and nothing is compared with the plain columns. No people work, no key.
            }
            else if (getEnvironmentVariable is null)
            {
                if (needed || stepCAtStake)
                    throw new InvalidOperationException(
                        "People need converting to the encrypted columns (or checking before rollout step (c)), which needs the key-encryption key: "
                        + "pass the environment with Security__Kek__Provider and its settings. Nothing was changed.");
            }
            else
            {
                var problem = PeopleSetup.UnicodeNormalizationProblem(compose) ?? OperatorAccounts.KeyProblem(getEnvironmentVariable);
                if (problem is null)
                {
                    people = MigratorPeople.Create(adminConnectionString, getEnvironmentVariable, wrapKek);
                    try
                    {
                        await PeopleBackfill.PreflightAsync(adminConnectionString, people, ct);
                    }
                    catch (PeopleBackfill.KeyUnusableException e)
                    {
                        problem = e.Message;
                        await people.DisposeAsync();
                        people = null;
                    }
                }

                if (problem is not null)
                {
                    if (needed)
                        throw new PeopleBackfill.KeyUnusableException(problem);
                    if (stepCAtStake)
                        throw new PeopleBackfill.StepCKeyUnusableException(problem);
                    await output.WriteLineAsync($"People: nobody needs converting; drift check skipped. {problem}");
                }
            }

            await using var migrationConnection = MigrationConnection(adminConnectionString, output);
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlServer(migrationConnection, o => o.CommandTimeout(commandTimeoutSeconds))
                .Options;
            var stepCPending = platformPending.Contains(PeopleEncryptedRequiredMigration);
            if (platformPending.Contains(PeopleEncryptedColumnsMigration))
                await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                    await MigrateToAsync(db, PeopleEncryptedColumnsMigration, ct);

            PeopleBackfill.Result? result = null;
            if (people is not null)
                result = await PeopleBackfill.RunAsync(adminConnectionString, people, output, ct);
            if (stepCPending && result is { Complete: false })
                throw new PeopleBackfill.StepCRefusedException(result);

            // Task 8 (ruling Q1): the account chain's step (c) runs 012, which still compares the plain addresses, so both chains go to step (c)
            // before either goes further: platform, then accounts, each only when pending.
            var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
                .UseSqlServer(migrationConnection, o => o.CommandTimeout(commandTimeoutSeconds))
                .Options;
            if (stepCPending)
                await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                    await MigrateToAsync(db, PeopleEncryptedRequiredMigration, ct);
            if (accountsStepCPending)
                await using (var accounts = new AccountsDbContext(accountsOptions))
                    await MigrateToAsync(accounts, IdentityInviteFingerprintRequiredMigration, ct);

            if (holdD)
            {
                // Final review B M4: a run that holds step (d) back holds every later migration of both chains back too; it applies the
                // platform migrations before step (d) (the completion marker's table among them).
                if (platformHeldTarget is not null && platformPending.Contains(platformHeldTarget))
                    await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                        await MigrateToAsync(db, platformHeldTarget, ct);
            }
            else
            {
                await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                    await db.Database.MigrateAsync(ct);
                await using (var accounts = new AccountsDbContext(accountsOptions))
                    await accounts.Database.MigrateAsync(ct);
            }

            await ConvergeAsync(adminConnectionString, ct);
            if (holdD && !holdStepD)
                await output.WriteLineAsync(HeldBackLine(removePlainPeople, markerAtStart && startedAtStepC));
            return result;
        }
        finally
        {
            if (people is not null)
                await people.DisposeAsync();
        }
    }

    /// <summary>The one line a run prints when it holds rollout step (d) back on a database with people. Names the switch; fixed text.</summary>
    internal static string HeldBackLine(bool switchGiven, bool stepCCompleteAtStart) =>
        "People data encryption step (d) (the plain name and address columns removed for good) and any later migration were not applied: "
        + (switchGiven
            ? $"{RemovePlainPeopleSwitch} was given, but when this run started step (c) was not applied in full with a completed migrator run "
              + $"recorded; this run completed it. Check every person with --verify-people, then run the migrator again with {RemovePlainPeopleSwitch}."
            : stepCCompleteAtStart
                ? $"they need {RemovePlainPeopleSwitch}. Pass it only once {NoPlainReader} and --verify-people is clean."
                : $"this run applied or completed step (c). Once {NoPlainReader} and --verify-people is clean, run the migrator again with "
                  + $"{RemovePlainPeopleSwitch}.");

    /// <summary>When step (d) is safe for the builds. True in both orders of the runbook (docs/operations/people-data-encryption.md, section 5).</summary>
    private const string NoPlainReader =
        "no build that reads the plain columns runs on any instance (one that needs none serves, or every instance is stopped)";

    /// <summary>The migration of <paramref name="migrations"/> right before <paramref name="migration"/> (null when it is the first or absent).</summary>
    private static string? Before(List<string> migrations, string migration)
    {
        var index = migrations.IndexOf(migration);
        return index > 0 ? migrations[index - 1] : null;
    }

    /// <summary>
    /// Final review B I4: refuses (<see cref="MigrationTargetBelowAppliedException"/>) when a target this run may migrate to (each of
    /// <paramref name="targets"/> that is pending) sorts below a migration of the chain that is already applied: EF Core would revert it.
    /// </summary>
    private static void RefuseTargetBelowApplied(List<string> applied, List<string> pending, params string?[] targets)
    {
        foreach (var target in targets)
        {
            if (target is null || !pending.Contains(target))
                continue;
            if (applied.FirstOrDefault(id => string.CompareOrdinal(id, target) > 0) is { } later)
                throw new MigrationTargetBelowAppliedException(target, later);
        }
    }

    /// <summary>Migrates <paramref name="context"/>'s chain to <paramref name="target"/>, never below an applied migration (final review B I4).</summary>
    private static async Task MigrateToAsync(DbContext context, string target, CancellationToken ct)
    {
        if ((await context.Database.GetAppliedMigrationsAsync(ct)).FirstOrDefault(id => string.CompareOrdinal(id, target) > 0) is { } later)
            throw new MigrationTargetBelowAppliedException(target, later);
        await context.GetService<IMigrator>().MigrateAsync(target, ct);
    }

    /// <summary>
    /// Final review B I4: the migrator never migrates to a target below an applied migration (that would run the applied migration's Down).
    /// Migration ids only. The migrator exits 6.
    /// </summary>
    public sealed class MigrationTargetBelowAppliedException(string target, string applied) : InvalidOperationException(
        $"Refusing to migrate to {target}: migration {applied} sorts after it and is already applied, so migrating to the target would run its Down. "
        + "Nothing of this step was applied. Give the later migration an id after the people data encryption migrations and run again.");

    /// <summary>The account migration of rollout step (d).</summary>
    public const string IdentityInvitePlaintextRemovedMigration = "20261218033246_IdentityInvitePlaintextRemoved";

    /// <summary>The variable that sets the migrations' statement timeout in seconds (final review B M6): a whole number, 0 for none.</summary>
    public const string CommandTimeoutVariable = "DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS";

    /// <summary>
    /// The migrations' statement timeout from <see cref="CommandTimeoutVariable"/>: <see cref="MigrationCommandTimeoutSeconds"/> when unset; null
    /// when set to anything but a whole number from 0 (no limit) up.
    /// </summary>
    public static int? CommandTimeoutSeconds(Func<string, string?>? getEnvironmentVariable)
    {
        var text = getEnvironmentVariable?.Invoke(CommandTimeoutVariable);
        if (string.IsNullOrWhiteSpace(text))
            return MigrationCommandTimeoutSeconds;
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }

    /// <summary>
    /// Final review (Task 9 review I1, B I3): records the completion marker (<see cref="PeopleSchemaStartupCheck.CompletedRunMarker"/>). The
    /// caller does this as the very last action of a run that exits 0, after every migration, repeatable, the policy rebuild and the grants,
    /// so it means "a run completed with rollout step (c) applied in full". Admin login, plain SQL.
    /// </summary>
    internal static async Task RecordCompletedRunAsync(string adminConnectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            SET NOCOUNT ON;
            UPDATE platform.MigratorMarker SET RecordedAt = SYSUTCDATETIME() WHERE Name = @Name;
            IF @@ROWCOUNT = 0
                INSERT platform.MigratorMarker (Name, RecordedAt) VALUES (@Name, SYSUTCDATETIME());
            """, conn) { CommandTimeout = 300 };
        cmd.Parameters.AddWithValue("@Name", PeopleSchemaStartupCheck.CompletedRunMarker);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> CompletedRunMarkerAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(PeopleSchemaStartupCheck.CompletedRunMarkerProbe, conn) { CommandTimeout = 300 };
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>Rollout step (d): the plain people columns dropped, old audit rows rewritten, tables rebuilt (people data encryption Task 8).</summary>
    public const string PeoplePlaintextRemovedMigration = "20261218033215_PeoplePlaintextRemoved";

    /// <summary>
    /// How long one migration statement may run by default: the audit rewrite and the rebuilds of step (d) can take minutes. Final review B M6:
    /// <see cref="CommandTimeoutVariable"/> raises it (or removes it with 0) when a rehearsal shows a rebuild needs longer.
    /// </summary>
    public const int MigrationCommandTimeoutSeconds = 7200;

    /// <summary>
    /// Task 8 (rulings Q2, Q3): before rollout step (d), read only, every person is verified with the key (the <c>--verify-people</c> report is
    /// printed). Throws <see cref="PeopleBackfill.StepDKeyUnusableException"/> when the key settings are missing or unusable and
    /// <see cref="PeopleBackfill.StepDRefusedException"/> when a person is not ready; a database collation other than the expected one is
    /// printed but does not block.
    /// </summary>
    private static async Task VerifyBeforeStepDAsync(string adminConnectionString, Func<string, string?>? getEnvironmentVariable, TextWriter output,
        Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek, CancellationToken ct)
    {
        var problem = getEnvironmentVariable is null
            ? "no key settings were given (Security__Kek__Provider and its settings)."
            : PeopleSetup.UnicodeNormalizationProblem(compose) ?? OperatorAccounts.KeyProblem(getEnvironmentVariable);
        if (problem is not null)
            throw new PeopleBackfill.StepDKeyUnusableException(problem);
        await using var people = MigratorPeople.Create(adminConnectionString, getEnvironmentVariable!, wrapKek);
        PeopleBackfill.Verification report;
        try
        {
            report = await PeopleBackfill.VerifyAsync(adminConnectionString, people, output, ct);
        }
        catch (KeyEncryptionUnavailableException)
        {
            throw new PeopleBackfill.StepDKeyUnusableException("the key-encryption key cannot be reached right now (KeyEncryptionUnavailableException).");
        }

        if (!report.StepDReady)
            throw new PeopleBackfill.StepDRefusedException();
    }

    /// <summary>
    /// Whether the superseded <c>[identity].usp_CreateInvite</c> refuses with 50162, that is whether the repeatables of a finished step (c) run
    /// are in place: the start-up check's probe (<see cref="PeopleSchemaStartupCheck.SupersededProcedureProbe"/>, rolled back). Read only.
    /// </summary>
    private static async Task<bool> SupersededProcedureRefusesAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(PeopleSchemaStartupCheck.SupersededProcedureProbe, conn) { CommandTimeout = 300 };
        var answers = new List<int>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                answers.Add(reader.GetInt32(0));
        return answers is [PeopleSchemaStartupCheck.SupersededProcedureError];
    }

    /// <summary>The account migration of step (c) that executes <c>012_invite_fingerprint_fill.sql</c>.</summary>
    public const string IdentityInviteFingerprintRequiredMigration = "20261217232906_IdentityInviteFingerprintRequired";

    /// <summary>
    /// Task 7 review m2, Task 8 ruling Q10: what our numbered scripts PRINT (counts only) is shown; EF Core migrations discard it. Only the
    /// messages of <see cref="ScriptCounts"/> are written: any other informational message (from SQL Server, or another migration) is not.
    /// </summary>
    internal static SqlConnection MigrationConnection(string adminConnectionString, TextWriter output)
    {
        var connection = new SqlConnection(adminConnectionString);
        connection.InfoMessage += (_, e) =>
        {
            foreach (SqlError message in e.Errors)
                if (message.Class == 0 && ScriptCounts.Any(p => p.IsMatch(message.Message)))
                    output.WriteLine(message.Message);
        };
        return connection;
    }

    /// <summary>The PRINT lines of our numbered scripts and migrations that the migrator shows: counts and fixed words only, nothing else matches.</summary>
    internal static readonly System.Text.RegularExpressions.Regex[] ScriptCounts =
    [
        // 012_invite_fingerprint_fill.sql
        new(@"^Invitations: \d+ given their person's fingerprint, \d+ void \(address changed\) and \d+ orphaned deleted\.$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // 013_people_audit_rewrite.sql
        new(@"^People audit rewrite: \d+ dealership\(s\) visited; change-log rows given markers: \d+ for Email, \d+ for DisplayName, \d+ for IdentityProviderSubject\.$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // PeoplePlaintextRemoved and IdentityInvitePlaintextRemoved: which kind of rebuild ran, one line per table (fixed text)
        new(@"^People data encryption step \(d\): (platform\.User|platform\.AuditLog|identity\.Invite) rebuilt (online|offline \(this edition has no online rebuild\))\.$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // PeoplePlaintextRemoved (Task 8 review m5): change-log rows of no listed dealership, a count
        new(@"^People audit rewrite: \d+ change-log row\(s\) belong to no dealership in platform\.Tenant and were not checked\.$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant),
    ];

    private static async Task ConvergeAsync(string adminConnectionString, CancellationToken ct)
    {
        // Plain ADO.NET: the scripts are executed verbatim (no EF format-string handling of braces).
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        foreach (var batch in SqlScripts.RepeatableBatches())
            await ExecAsync(conn, batch, ct);
        await ExecAsync(conn, "EXEC security.usp_RebuildTenantPolicies;", ct);
        await ExecAsync(conn, "EXEC security.usp_ApplyGrants;", ct);
    }

    private static async Task ExecAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
