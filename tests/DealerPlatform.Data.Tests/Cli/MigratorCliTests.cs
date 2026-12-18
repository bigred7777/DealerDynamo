using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Migrator;

namespace DealerPlatform.Data.Tests.Cli;

public class MigratorCliTests
{
    // A connection string that cannot connect: the guard must refuse before anything touches a database.
    internal const string Unreachable = "Server=tcp:192.0.2.1,1;Database=x;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=true";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    public async Task Seed_dev_is_refused_unless_explicitly_allowed(string? allow)
    {
        var err = new StringWriter();
        var exit = await MigratorCli.RunAsync([Unreachable, "--seed-dev"],
            name => name == MigratorCli.AllowDevSeedVariable ? allow : null, TextWriter.Null, err);

        Assert.NotEqual(0, exit);
        Assert.Contains("--seed-dev", err.ToString());
        Assert.Contains("DEALERPLATFORM_ALLOW_DEV_SEED=1", err.ToString());
    }

    [Theory]
    [InlineData("--seed-dev")]
    [InlineData("--create-operator")]
    [InlineData("--remove-plain-people")]
    public async Task Verify_people_runs_alone(string other)
    {
        var err = new StringWriter();
        string[] args = other == "--create-operator" ? [Unreachable, "--verify-people", other, "ops@example.com"] : [Unreachable, "--verify-people", other];

        Assert.Equal(1, await MigratorCli.RunAsync(args, _ => "1", TextWriter.Null, err));
        Assert.Contains("--verify-people reads only and runs alone", err.ToString(), StringComparison.Ordinal);
    }

    /// <summary>People data encryption Task 6: without a usable key-encryption key <c>--verify-people</c> refuses (4) before touching the database.</summary>
    [Fact]
    public async Task Verify_people_without_a_usable_key_exits_4()
    {
        var err = new StringWriter();
        Assert.Equal(4, await MigratorCli.RunAsync([Unreachable, "--verify-people"], name => name == "DOTNET_ENVIRONMENT" ? "Production" : null, TextWriter.Null, err));
        Assert.StartsWith("Refusing --verify-people:", err.ToString(), StringComparison.Ordinal);

        var noIcu = new StringWriter();
        Assert.Equal(4, await MigratorCli.RunAsync([Unreachable, "--verify-people"], TestPeople.MigratorEnvironment(), TextWriter.Null, noIcu,
            CancellationToken.None, compose: s => s));
        Assert.Contains("Unicode normalisation", noIcu.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Final review B M6: the migrations' statement timeout is a setting (default 7200 s, 0 for none); anything else is a usage error.</summary>
    [Theory]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("two hours")]
    [InlineData("99999999999")]
    public async Task An_unusable_statement_timeout_is_refused_before_anything_touches_the_database(string value)
    {
        var err = new StringWriter();
        Assert.Equal(1, await MigratorCli.RunAsync([Unreachable], name => name == DatabaseMigrator.CommandTimeoutVariable ? value : null, TextWriter.Null, err));
        Assert.Contains("DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS must be a whole number of seconds", err.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 7200)]
    [InlineData("", 7200)]
    [InlineData("0", 0)]
    [InlineData("14400", 14400)]
    public void The_statement_timeout_defaults_to_7200_seconds(string? value, int expected) =>
        Assert.Equal(expected, DatabaseMigrator.CommandTimeoutSeconds(name => name == DatabaseMigrator.CommandTimeoutVariable ? value : null));

    /// <summary>
    /// Final re-review N3: an unknown or misspelt switch, in any form, is refused (exit 1) before anything touches the database (the connection
    /// string cannot connect: a migrating run would exit 6). Only the switch's own name is printed, up to any "=".
    /// </summary>
    [Theory]
    [InlineData(new[] { "--verify-poeple" }, "--verify-poeple")]
    [InlineData(new[] { "--verify_people" }, "--verify_people")]
    [InlineData(new[] { "--remove-plain-people", "--Seed-Dev" }, "--Seed-Dev")]
    [InlineData(new[] { "--verify-people", "--quiet" }, "--quiet")]
    [InlineData(new[] { "--create-operator", "ops@example.com", "--force" }, "--force")]
    [InlineData(new[] { "--create-operator=ops@example.com" }, "--create-operator")]
    [InlineData(new[] { "--Password x;User Id=sa" }, "(an argument beginning with --, not printed)")]
    [InlineData(new[] { "--" }, "(an argument beginning with --, not printed)")]
    public async Task An_unknown_switch_is_refused_and_nothing_is_done(string[] rest, string named)
    {
        var (output, err) = (new StringWriter(), new StringWriter());

        Assert.Equal(1, await MigratorCli.RunAsync([Unreachable, .. rest], _ => "1", output, err));

        Assert.Equal($"Unknown argument {named}. Nothing was changed.{Environment.NewLine}", err.ToString());
        Assert.Equal("", output.ToString());
        Assert.DoesNotContain("@", err.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password", err.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Final re-review N3: a second positional argument is refused in every form (exit 1); its text (a connection string) is not printed.</summary>
    [Theory]
    [InlineData(new[] { "Password=second" }, 2)]
    [InlineData(new[] { "--seed-dev", "Password=second" }, 3)]
    [InlineData(new[] { "--verify-people", "Password=second" }, 3)]
    [InlineData(new[] { "--create-operator", "ops@example.com", "Password=second" }, 4)]
    public async Task A_second_positional_argument_is_refused_and_nothing_is_done(string[] rest, int position)
    {
        var (output, err) = (new StringWriter(), new StringWriter());

        Assert.Equal(1, await MigratorCli.RunAsync([Unreachable, .. rest], _ => "1", output, err));

        Assert.Equal($"Unexpected argument at position {position}: only one connection string is taken. Nothing was changed.{Environment.NewLine}",
            err.ToString());
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task Missing_connection_string_prints_usage()
    {
        var err = new StringWriter();
        Assert.Equal(1, await MigratorCli.RunAsync([], _ => null, TextWriter.Null, err));
        Assert.Contains("Usage", err.ToString());
    }
}

[Collection("sql")]
public class MigratorCliDatabaseTests(SqlServerFixture sql)
{
    /// <summary>On a database of its own (people data encryption Task 6): a migrator run converts every person it sees.</summary>
    [Fact]
    public async Task Seed_dev_runs_when_allowed()
    {
        await using var database = await ScratchDatabase.CreateAsync(sql, "SeedDev");
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await MigratorCli.RunAsync([database.ConnectionString, "--seed-dev"],
            TestPeople.MigratorEnvironment((MigratorCli.AllowDevSeedVariable, "1")), output, error);

        Assert.True(exit == 0, error.ToString());
        Assert.Contains("Dev data seeded.", output.ToString());
    }

    /// <summary>
    /// People data encryption Task 3: the seed writes its people encrypted, so without a usable key-encryption key it is refused before
    /// anything touches the database (exit 2): the connection string cannot even connect, so reaching the database would throw instead.
    /// </summary>
    [Theory]
    [InlineData("no provider in Production")]
    [InlineData("local key not allowed in Production")]
    [InlineData("malformed local key")]
    public async Task Seed_dev_without_a_usable_key_is_refused_before_anything_changes(string variant)
    {
        (string, string?)[] variables = variant switch
        {
            "no provider in Production" => [(MigratorCli.AllowDevSeedVariable, "1"), ("DOTNET_ENVIRONMENT", null), ("Security__Kek__Provider", null), ("Encryption__LocalKek", null)],
            "local key not allowed in Production" => [(MigratorCli.AllowDevSeedVariable, "1"), ("DOTNET_ENVIRONMENT", "Production")],
            _ => [(MigratorCli.AllowDevSeedVariable, "1"), ("Encryption__LocalKek", "not-a-key")],
        };
        var (output, error) = (new StringWriter(), new StringWriter());

        var exit = await MigratorCli.RunAsync([MigratorCliTests.Unreachable, "--seed-dev"], TestPeople.MigratorEnvironment(variables), output, error);

        Assert.Equal(2, exit);
        Assert.Contains("Refusing --seed-dev", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Nothing was changed.", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TestPeople.Kek, output + error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Task 3 review m4: without Unicode normalisation (a host without ICU, stood for by a composition that leaves its input as it is, through
    /// the command's seam: a child process in globalization-invariant mode would be refused by the SQL client itself first) the seed is
    /// refused with the migrator's own message before anything touches the database (the connection string cannot even connect).
    /// </summary>
    [Fact]
    public async Task Seed_dev_without_Unicode_normalisation_is_refused_before_anything_changes()
    {
        var (output, error) = (new StringWriter(), new StringWriter());

        var exit = await MigratorCli.RunAsync([MigratorCliTests.Unreachable, "--seed-dev"],
            TestPeople.MigratorEnvironment((MigratorCli.AllowDevSeedVariable, "1")), output, error, CancellationToken.None, compose: s => s);

        Assert.Equal(2, exit);
        Assert.StartsWith($"Refusing --seed-dev: {DealerPlatform.Security.People.PeopleSetup.UnicodeNormalizationProblem(s => s)} Nothing was changed.",
            error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated", output.ToString(), StringComparison.Ordinal);
    }
}
