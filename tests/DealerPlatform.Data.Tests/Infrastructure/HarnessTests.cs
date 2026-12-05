using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Data.Tests.Infrastructure;

[Collection("sql")]
public class HarnessTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Database_migrates_on_empty_server()
    {
        await using var conn = new SqlConnection(sql.AdminConnectionString);
        await conn.OpenAsync();

        await using var schemas = new SqlCommand("SELECT COUNT(*) FROM sys.schemas WHERE name = 'dbo'", conn);
        Assert.Equal(1, (int)(await schemas.ExecuteScalarAsync())!);

        await using var history = new SqlCommand(
            "SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId LIKE '%[_]Initial'", conn);
        Assert.Equal(1, (int)(await history.ExecuteScalarAsync())!);
    }
}
