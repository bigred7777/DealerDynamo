using System.Net.Mail;
using DealerPlatform.Identity;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;

namespace DealerPlatform.Migrator;

/// <summary>
/// Command line: <c>DealerPlatform.Migrator &lt;admin-connection-string&gt; [--remove-plain-people] [--seed-dev] [--create-operator &lt;email&gt;]</c>,
/// or <c>DealerPlatform.Migrator &lt;admin-connection-string&gt; --verify-people</c> (read only, alone). Every form but <c>--verify-people</c>
/// migrates first, under the same rules (<see cref="DatabaseMigrator"/>): rollout step (d) on a database with people needs
/// <c>--remove-plain-people</c> and a completed earlier run, whatever else the command does.
/// <para>
/// Output names ids, counts and exception type names only. An exception out of the migration is reported by its type (and SQL error number)
/// and stack trace, never by its message: a SQL Server message can quote a duplicate key value (an address, a fingerprint).
/// </para>
/// </summary>
public static class MigratorCli
{
    /// <summary>Must be exactly "1" for <c>--seed-dev</c> to run: dev data must never be written to a real environment by accident.</summary>
    public const string AllowDevSeedVariable = "DEALERPLATFORM_ALLOW_DEV_SEED";

    public const string ConnectionVariable = "DEALERPLATFORM_ADMIN_CONNECTION";

    /// <summary>The new operator's password for <c>--create-operator</c>: read from the environment, never from the command line, never echoed.</summary>
    public const string OperatorPasswordVariable = "DEALERPLATFORM_OPERATOR_PASSWORD";

    private const string SeedDev = "--seed-dev";
    private const string CreateOperator = "--create-operator";
    private const string VerifyPeople = "--verify-people";
    private const string RemovePlainPeople = DatabaseMigrator.RemovePlainPeopleSwitch;

    /// <summary>
    /// Returns the process exit code: 0 success, 1 usage error (among them any unknown argument beginning with <c>--</c> and a
    /// second positional argument, in every form: nothing is done), 2 <c>--seed-dev</c> refused, 3 <c>--create-operator</c> refused or failed,
    /// 4 people need converting (or rollout step (c) is to come on a database with people, or <c>--verify-people</c> was asked, or rollout step
    /// (d) is due) and the key-encryption key, the existing dealership keys or Unicode normalisation cannot be used: nothing was changed (a wrong
    /// key-encryption key is exit 4 only for the backfill's pre-flight; the verification lists the dealerships instead, exit 5), 5 the people backfill is incomplete (collisions, addresses without a fingerprint,
    /// skipped dealerships, the key-encryption key lost mid-run: run again; while rollout step (c) is pending the run then stops right after
    /// the backfill, see <see cref="PeopleBackfill.StepCRefusedException"/>; or, before anything changed, invitations step (c) could never
    /// resolve were found, see <see cref="PeopleBackfill.InvitationsUnresolvableException"/>; or rollout step (d) is due and the people
    /// verification before it is not clean, nothing changed) or <c>--verify-people</c> found a problem, 6 the migration failed, or the dev
    /// seed or the operator account creation after a complete migration threw (the exception's type is printed, never its message). Exit 3
    /// after a full migration too, when the operator account could not be created. The completion marker is recorded only on exit 0, as the
    /// very last action.
    /// </summary>
    public static Task<int> RunAsync(string[] args, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        CancellationToken ct = default) =>
        RunAsync(args, getEnvironmentVariable, output, error, ct, compose: null);

    /// <inheritdoc cref="RunAsync(string[], Func{string, string?}, TextWriter, TextWriter, CancellationToken)"/>
    internal static Task<int> RunAsync(string[] args, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        CancellationToken ct, Func<string, string>? compose) =>
        RunAsync(args, getEnvironmentVariable, output, error, ct, compose, wrapKek: null, holdStepD: false);

    /// <inheritdoc cref="RunAsync(string[], Func{string, string?}, TextWriter, TextWriter, CancellationToken)"/>
    internal static Task<int> RunAsync(string[] args, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        CancellationToken ct, Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek) =>
        RunAsync(args, getEnvironmentVariable, output, error, ct, compose, wrapKek, holdStepD: false);

    /// <inheritdoc cref="RunAsync(string[], Func{string, string?}, TextWriter, TextWriter, CancellationToken)"/>
    /// <param name="compose">Unicode normalisation form C as this runtime does it (null: the default); a test passes one that does not compose
    /// to stand for a host without ICU (see <see cref="PeopleSetup.UnicodeNormalizationProblem"/>). A test seam, so internal.</param>
    /// <param name="wrapKek">Test seam: wraps the key-encryption key provider the people backfill uses.</param>
    /// <param name="holdStepD">Test seam (people data encryption Task 8, ruling Q5): rollout step (d) is never applied. No switch or variable
    /// sets it; only tests of steps (b) and (c) pass it.</param>
    /// <summary>
    /// Final re-review N3: how an unknown <c>--</c> argument is named in the refusal: its text up to the first "=", when that is a plain switch
    /// name (letters, digits, "-" and "_", at most 40 characters); otherwise no text of it at all.
    /// </summary>
    internal static string SwitchNameForOutput(string argument)
    {
        var equals = argument.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? argument : argument[..equals];
        return name.Length is > 2 and <= 40 && name.Skip(2).All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? name
            : "(an argument beginning with --, not printed)";
    }

    internal static async Task<int> RunAsync(string[] args, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        CancellationToken ct, Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek, bool holdStepD)
    {
        var seedDev = args.Contains(SeedDev);
        var verify = args.Contains(VerifyPeople);
        var removePlainPeople = args.Contains(RemovePlainPeople);
        string? operatorEmail = null;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == SeedDev || args[i] == VerifyPeople || args[i] == RemovePlainPeople)
                continue;
            if (args[i] == CreateOperator)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    await error.WriteLineAsync($"Usage: {CreateOperator} <email> (the password comes from {OperatorPasswordVariable}).");
                    return 1;
                }

                operatorEmail = args[++i];
                continue;
            }

            // Final re-review N3: a misspelt switch (say --verify-poeple) must not turn into a migrating run. Only the switch's own name is
            // printed, up to any "=", and only when it looks like a switch name (an argument can carry an address or a password).
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                await error.WriteLineAsync($"Unknown argument {SwitchNameForOutput(args[i])}. Nothing was changed.");
                return 1;
            }

            // Final re-review N3: one positional argument at most (the connection string), in every form. Its text is never printed: it may
            // hold a password.
            if (positional.Count == 1)
            {
                await error.WriteLineAsync($"Unexpected argument at position {i + 1}: only one connection string is taken. Nothing was changed.");
                return 1;
            }

            positional.Add(args[i]);
        }

        var connectionString = positional.Count > 0 ? positional[0] : getEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync($"Usage: DealerPlatform.Migrator <admin-connection-string> [{RemovePlainPeople}] [{SeedDev}] [{CreateOperator} <email>] | {VerifyPeople} (or set {ConnectionVariable})");
            return 1;
        }

        if (verify)
        {
            if (seedDev || removePlainPeople || operatorEmail is not null)
            {
                await error.WriteLineAsync($"Usage: {VerifyPeople} reads only and runs alone: DealerPlatform.Migrator <admin-connection-string> {VerifyPeople}");
                return 1;
            }

            return await VerifyAsync(connectionString, getEnvironmentVariable, output, error, compose, wrapKek, ct);
        }

        if (DatabaseMigrator.CommandTimeoutSeconds(getEnvironmentVariable) is not { } commandTimeoutSeconds)
        {
            await error.WriteLineAsync($"Usage: {DatabaseMigrator.CommandTimeoutVariable} must be a whole number of seconds (0: no limit). Nothing was changed.");
            return 1;
        }

        // Checked before anything touches the database.
        if (seedDev && getEnvironmentVariable(AllowDevSeedVariable) != "1")
        {
            await error.WriteLineAsync(
                $"Refusing {SeedDev}: it writes demo data. Set {AllowDevSeedVariable}=1 to confirm this is a development database. Nothing was changed.");
            return 2;
        }

        // People data encryption Task 3: the seed writes its people encrypted, so it needs the key-encryption key and Unicode
        // normalisation (ICU); both are checked before anything touches the database.
        if (seedDev && (PeopleSetup.UnicodeNormalizationProblem(compose) ?? OperatorAccounts.KeyProblem(getEnvironmentVariable)) is { } seedProblem)
        {
            await error.WriteLineAsync($"Refusing {SeedDev}: {seedProblem} Nothing was changed.");
            return 2;
        }

        var operatorPassword = getEnvironmentVariable(OperatorPasswordVariable);
        if (operatorEmail is not null)
        {
            var problems = CheckOperator(operatorEmail, operatorPassword);
            // The account store needs the key-encryption key: check it before migrating, so a refusal changes nothing (M8).
            if (problems.Count == 0 && OperatorAccounts.KeyProblem(getEnvironmentVariable) is { } keyProblem)
                problems.Add(keyProblem);
            if (problems.Count > 0)
            {
                // The messages describe the rules; they never include the password.
                await error.WriteLineAsync($"Refusing {CreateOperator}: {string.Join(" ", problems)} Nothing was changed.");
                return 3;
            }
        }

        PeopleBackfill.Result? backfill;
        try
        {
            backfill = await DatabaseMigrator.MigrateAsync(connectionString, getEnvironmentVariable, output, ct, compose, wrapKek, holdStepD,
                removePlainPeople, commandTimeoutSeconds);
        }
        catch (PeopleBackfill.KeyUnusableException e)
        {
            await error.WriteLineAsync($"Refusing to migrate: people need converting to the encrypted columns, but {e.Message} Nothing was changed.");
            return 4;
        }
        catch (PeopleBackfill.StepCKeyUnusableException e)
        {
            await error.WriteLineAsync(e.Message);
            return 4;
        }
        catch (DatabaseMigrator.MigrationTargetBelowAppliedException e)
        {
            await error.WriteLineAsync(e.Message);
            return 6;
        }
        catch (PeopleBackfill.StepDKeyUnusableException e)
        {
            await error.WriteLineAsync(e.Message);
            return 4;
        }
        catch (PeopleBackfill.StepDRefusedException e)
        {
            await error.WriteLineAsync(e.Message);
            return 5;
        }
        catch (PeopleBackfill.InvitationsUnresolvableException e)
        {
            await error.WriteLineAsync(e.Message);
            return 5;
        }
        catch (PeopleBackfill.StepCRefusedException e)
        {
            await error.WriteLineAsync(e.Message);
            return 5;
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"Migration failed: {Describe(e)}");
            return 6;
        }

        await output.WriteLineAsync("Database migrated.");
        // Final review B M5: what follows a complete migration is reported like the migration: by type, never by message (exit 6).
        try
        {
            if (seedDev)
            {
                await using (var people = MigratorPeople.Create(connectionString, getEnvironmentVariable))
                    await DevSeed.RunAsync(connectionString, people, ct);
                await output.WriteLineAsync("Dev data seeded.");
            }

            if (operatorEmail is not null)
            {
                var created = await OperatorAccounts.CreateAsync(connectionString, operatorEmail, operatorPassword!, getEnvironmentVariable, ct);
                if (!created.Succeeded)
                {
                    await error.WriteLineAsync($"Operator account was not created: {string.Join(" ", created.Errors)} The database was migrated in full.");
                    return 3;
                }

                await output.WriteLineAsync("Operator account created.");
            }

            if (backfill is { Complete: false })
            {
                await error.WriteLineAsync("The people backfill is incomplete (see above): run the migrator again once the problems are resolved.");
                return 5;
            }

            // Final review (Task 9 review I1, B I3): the very last action of a run that exits 0, with step (c) applied in full.
            await DatabaseMigrator.RecordCompletedRunAsync(connectionString, ct);
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"Failed after the database was migrated in full: {Describe(e)}");
            return 6;
        }

        return 0;
    }

    private static async Task<int> VerifyAsync(string connectionString, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        Func<string, string>? compose, Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek, CancellationToken ct)
    {
        if ((PeopleSetup.UnicodeNormalizationProblem(compose) ?? OperatorAccounts.KeyProblem(getEnvironmentVariable)) is { } problem)
        {
            await error.WriteLineAsync($"Refusing {VerifyPeople}: {problem}");
            return 4;
        }

        try
        {
            await using var people = MigratorPeople.Create(connectionString, getEnvironmentVariable, wrapKek);
            var report = await PeopleBackfill.VerifyAsync(connectionString, people, output, ct);
            return report.Clean ? 0 : 5;
        }
        catch (KeyEncryptionUnavailableException)
        {
            await error.WriteLineAsync($"{VerifyPeople} stopped: the key-encryption key cannot be reached right now (KeyEncryptionUnavailableException).");
            return 4;
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"{VerifyPeople} failed: {Describe(e)}");
            return 6;
        }
    }

    /// <summary>An exception by its types, SQL error numbers and stack trace: never a message (it can quote a duplicate key value).</summary>
    internal static string Describe(Exception e)
    {
        var text = new System.Text.StringBuilder();
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            text.Append(x == e ? "" : " <- ").Append(x.GetType().FullName);
            if (x is Microsoft.Data.SqlClient.SqlException sql)
                text.Append(" (SQL error ").Append(string.Join(", ", sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Select(r => r.Number))).Append(')');
        }

        text.Append('.').AppendLine().Append(e.StackTrace);
        return text.ToString();
    }

    private static List<string> CheckOperator(string email, string? password)
    {
        var problems = new List<string>();
        if (!MailAddress.TryCreate(email, out var parsed) || parsed.Address != email || System.Text.Encoding.UTF8.GetByteCount(email) > IdentityAccount.MaxEmailBytes)
            problems.Add("The operator email address is not valid.");
        if (string.IsNullOrEmpty(password))
            problems.Add($"Set {OperatorPasswordVariable} to the new operator's password.");
        else
            problems.AddRange(PasswordPolicy.Check(password));
        return problems;
    }
}
