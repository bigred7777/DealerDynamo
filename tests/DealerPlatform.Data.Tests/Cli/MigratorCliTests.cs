using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Migrator;

namespace DealerPlatform.Data.Tests.Cli;

public class MigratorCliTests
{
    // A connection string that cannot connect: the guard must refuse before anything touches a database.
    private const string Unreachable = "Server=tcp:192.0.2.1,1;Database=x;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=true";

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
        var exit = await MigratorCli.RunAsync([sql.AdminConnectionString, "--seed-dev"],
            name => name == MigratorCli.AllowDevSeedVariable ? "1" : null, output, TextWriter.Null);

        Assert.Equal(0, exit);
        Assert.Contains("Dev data seeded.", output.ToString());
    }
}
