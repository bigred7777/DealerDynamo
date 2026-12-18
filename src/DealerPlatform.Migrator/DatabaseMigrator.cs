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
    /// plain columns. Step (d) is applied only by a run that starts with step (c) already applied in full (Task 8 review I1: the platform
    /// migration, the account migration and the refusing <c>usp_CreateInvite</c> of that run's repeatables), after a read-only verification of every
    /// person with the key (<see cref="PeopleBackfill.StepDKeyUnusableException"/>, exit code 4;
    /// <see cref="PeopleBackfill.StepDRefusedException"/>, exit code 5; nothing changed in either case). A run that applies step (c) holds
    /// step (d) back and says so. Without any person (a fresh database) everything is applied in one run.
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
    public static Task<PeopleBackfill.Result?> MigrateAsync(string adminConnectionString, Func<string, string?>? getEnvironmentVariable = null,
        TextWriter? output = null, CancellationToken ct = default) =>
        MigrateAsync(adminConnectionString, getEnvironmentVariable, output, ct, compose: null, wrapKek: null, holdStepD: false);

    /// <summary>The migration that adds the encrypted people columns: the backfill runs right after it.</summary>
    public const string PeopleEncryptedColumnsMigration = "20261214152801_PeopleEncryptedColumns";

    /// <summary>Rollout step (c): the people columns become required (guarded). Not applied while the backfill leaves anyone unconverted.</summary>
    public const string PeopleEncryptedRequiredMigration = "20261217232834_PeopleEncryptedRequired";

    /// <inheritdoc cref="MigrateAsync(string, Func{string, string?}?, TextWriter?, CancellationToken)"/>
    /// <param name="compose">Test seam: Unicode normalisation as this runtime does it (see <see cref="PeopleSetup.UnicodeNormalizationProblem"/>).</param>
    /// <param name="wrapKek">Test seam: wraps the key-encryption key provider (a key vault that goes away mid-run).</param>
    /// <param name="holdStepD">Test seam (Task 8 ruling Q5): hold rollout step (d) back whatever the database, so the tests of steps (b) and (c)
    /// can run the migrator again on a database that keeps its plain columns. Internal only: no setting, variable or switch reaches it.</param>
    internal static async Task<PeopleBackfill.Result?> MigrateAsync(string adminConnectionString, Func<string, string?>? getEnvironmentVariable,
        TextWriter? output, CancellationToken ct, Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek,
        bool holdStepD)
    {
        output ??= TextWriter.Null;
        // Task 7 review I1: before anything changes, while the invitation half of step (c) is to come, the invitations it could neither fill nor
        // delete stop the run (exit code 5): otherwise the platform half would commit and the account half fail on every run.
        var accountsStepCPending = await AccountsPendingAsync(adminConnectionString, IdentityInviteFingerprintRequiredMigration, ct);
        if (accountsStepCPending
            && await PeopleBackfill.UnresolvableInvitationsAsync(adminConnectionString, ct) is { Total: > 0 } unresolvable)
            throw new PeopleBackfill.InvitationsUnresolvableException(unresolvable);

        var needed = await PeopleBackfill.IsNeededAsync(adminConnectionString, ct);
        bool stepC, startedAtStepC;
        await using (var conn = new SqlConnection(adminConnectionString))
        {
            await conn.OpenAsync(ct);
            stepC = await PeopleBackfill.StepCAppliedAsync(conn, ct);
            // Task 8 review I1: step (c) is three pieces committed one after the other (the platform migration, the account migration with
            // 012, the repeatables). The run "starts at step (c)" only when all three are in place at its start; a run that finds step (c)
            // half applied completes it and holds step (d) back, like any run that applies step (c).
            startedAtStepC = stepC && !accountsStepCPending && await SupersededProcedureRefusesAsync(conn, ct);
        }

        // People data encryption Task 8 (rulings Q2, Q3): rollout step (d) removes the plain columns for good. It is applied only by a run that
        // starts at step (c), after a read-only verification of every person with the key (exit 4 without a usable key, exit 5 when not clean,
        // nothing changed either way); a run that applies step (c) holds it back. With no person at all (a fresh database) nothing is at stake.
        List<string> platformPending;
        await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(adminConnectionString).Options,
                         new NullTenantContext()))
            platformPending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        var stepDPending = platformPending.Contains(PeoplePlaintextRemovedMigration);
        var stepDAtStake = stepDPending && await PeopleBackfill.AnyPersonAsync(adminConnectionString, ct);
        var holdD = stepDAtStake && (holdStepD || !startedAtStepC);
        if (stepDAtStake && !holdD)
            await VerifyBeforeStepDAsync(adminConnectionString, getEnvironmentVariable, output, compose, wrapKek, ct);

        MigratorPeople? people = null;
        try
        {
            if (stepC)
            {
                // Rollout step (c) is applied: nobody can be unconverted and nothing is compared with the plain columns. No people work, no key.
            }
            else if (getEnvironmentVariable is null)
            {
                if (needed)
                    throw new InvalidOperationException(
                        "People need converting to the encrypted columns, which needs the key-encryption key: pass the environment with "
                        + "Security__Kek__Provider and its settings. Nothing was changed.");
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
                    await output.WriteLineAsync($"People: nobody needs converting; drift check skipped. {problem}");
                }
            }

            await using var migrationConnection = MigrationConnection(adminConnectionString, output);
            var options = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlServer(migrationConnection, o => o.CommandTimeout(MigrationCommandTimeoutSeconds))
                .Options;
            bool stepCPending;
            await using (var db = new PlatformDbContext(options, new NullTenantContext()))
            {
                var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
                if (pending.Contains(PeopleEncryptedColumnsMigration))
                    await db.GetService<IMigrator>().MigrateAsync(PeopleEncryptedColumnsMigration, ct);
                stepCPending = pending.Contains(PeopleEncryptedRequiredMigration);
            }

            PeopleBackfill.Result? result = null;
            if (people is not null)
                result = await PeopleBackfill.RunAsync(adminConnectionString, people, output, ct);
            if (stepCPending && result is { Complete: false })
                throw new PeopleBackfill.StepCRefusedException(result);

            // Task 8 (ruling Q1): the account chain's step (c) runs 012, which still compares the plain addresses, so both chains go to step (c)
            // before either goes further: platform, then accounts, each only when pending (a target behind the database would migrate down).
            var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
                .UseSqlServer(migrationConnection, o => o.CommandTimeout(MigrationCommandTimeoutSeconds))
                .Options;
            if (stepCPending)
                await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                    await db.GetService<IMigrator>().MigrateAsync(PeopleEncryptedRequiredMigration, ct);
            await using (var accounts = new AccountsDbContext(accountsOptions))
                if ((await accounts.Database.GetPendingMigrationsAsync(ct)).Contains(IdentityInviteFingerprintRequiredMigration))
                    await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintRequiredMigration, ct);

            if (!holdD)
            {
                await using (var db = new PlatformDbContext(options, new NullTenantContext()))
                    await db.Database.MigrateAsync(ct);
                await using (var accounts = new AccountsDbContext(accountsOptions))
                    await accounts.Database.MigrateAsync(ct);
            }

            await ConvergeAsync(adminConnectionString, ct);
            if (holdD && !holdStepD)
                await output.WriteLineAsync(
                    "People data encryption step (d) (the plain name and address columns removed) was not applied: this run applied step (c). "
                    + "Check every person with --verify-people, then run the migrator again with the key settings.");
            return result;
        }
        finally
        {
            if (people is not null)
                await people.DisposeAsync();
        }
    }

    /// <summary>Rollout step (d): the plain people columns dropped, old audit rows rewritten, tables rebuilt (people data encryption Task 8).</summary>
    public const string PeoplePlaintextRemovedMigration = "20261218033215_PeoplePlaintextRemoved";

    /// <summary>How long one migration statement may run: the audit rewrite and the rebuilds of step (d) can take minutes.</summary>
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

    private static async Task<bool> AccountsPendingAsync(string adminConnectionString, string migration, CancellationToken ct)
    {
        await using var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(adminConnectionString).Options);
        return (await accounts.Database.GetPendingMigrationsAsync(ct)).Contains(migration);
    }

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
