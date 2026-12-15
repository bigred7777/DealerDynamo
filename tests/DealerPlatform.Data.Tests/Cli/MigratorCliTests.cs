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
    [Fact]
    public async Task Seed_dev_runs_when_allowed()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await MigratorCli.RunAsync([sql.AdminConnectionString, "--seed-dev"],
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
