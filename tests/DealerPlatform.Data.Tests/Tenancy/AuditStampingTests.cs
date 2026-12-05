using DealerPlatform.Data.Common;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

public class AuditRow : Entity
{
    public string Name { get; set; } = "";
}

public sealed class AuditContext(DbContextOptions<AuditContext> options, ITenantContext tenant)
    : PlatformDbContext(options, tenant)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<AuditRow>().ToTable("AuditTestRow");
        base.OnModelCreating(mb);
    }
}

[Collection("sql")]
public class AuditStampingTests(SqlServerFixture sql) : IAsyncLifetime
{
    private sealed record Ctx(Guid? TenantId, Guid? UserId) : ITenantContext;

    // dbo.AuditTestRow is a throwaway table outside the manifest (dp_app has no rights on it), so these
    // audit-stamping tests use the admin connection; RLS and grants are covered in RlsBehaviorTests/GrantTests.
    private AuditContext Create(Guid? user) => new(
        new DbContextOptionsBuilder<AuditContext>().UseSqlServer(sql.AdminConnectionString).Options,
        new Ctx(null, user));

    private async Task ExecAsync(string text)
    {
        await using var conn = new SqlConnection(sql.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(text, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task InitializeAsync() => ExecAsync("""
        DROP TABLE IF EXISTS dbo.AuditTestRow;
        CREATE TABLE dbo.AuditTestRow (
            Id uniqueidentifier NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL,
            CreatedAt datetime2(3) NOT NULL, UpdatedAt datetime2(3) NOT NULL,
            CreatedBy uniqueidentifier NULL, UpdatedBy uniqueidentifier NULL, RowVersion rowversion NOT NULL);
        """);

    public Task DisposeAsync() => ExecAsync("DROP TABLE IF EXISTS dbo.AuditTestRow;");

    [Fact]
    public async Task Added_sets_both_stamps_in_utc_from_user()
    {
        var user = Guid.NewGuid();
        var before = DateTime.UtcNow.AddSeconds(-1);
        var row = new AuditRow { Name = "a" };
        await using (var db = Create(user))
        {
            db.Add(row);
            await db.SaveChangesAsync();
        }

        await using var read = Create(null);
        var saved = await read.Set<AuditRow>().AsNoTracking().SingleAsync(r => r.Id == row.Id);
        Assert.Equal(user, saved.CreatedBy);
        Assert.Equal(user, saved.UpdatedBy);
        Assert.InRange(saved.CreatedAt, before, DateTime.UtcNow.AddSeconds(1));
        Assert.InRange(saved.UpdatedAt, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task Modified_changes_updated_but_keeps_created()
    {
        var creator = Guid.NewGuid();
        var editor = Guid.NewGuid();
        var row = new AuditRow { Name = "a" };
        await using (var db = Create(creator)) { db.Add(row); await db.SaveChangesAsync(); }
        await using var read = Create(null);
        var first = await read.Set<AuditRow>().AsNoTracking().SingleAsync(r => r.Id == row.Id);

        await Task.Delay(20);
        await using (var db = Create(editor))
        {
            var tracked = await db.Set<AuditRow>().SingleAsync(r => r.Id == row.Id);
            tracked.Name = "b";
            await db.SaveChangesAsync();
        }

        var second = await read.Set<AuditRow>().AsNoTracking().SingleAsync(r => r.Id == row.Id);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        Assert.Equal(creator, second.CreatedBy);
        Assert.Equal(editor, second.UpdatedBy);
        Assert.True(second.UpdatedAt > first.UpdatedAt);
    }

    [Fact]
    public async Task Detached_update_keeps_stored_created_stamps()
    {
        var creator = Guid.NewGuid();
        var editor = Guid.NewGuid();
        var row = new AuditRow { Name = "a" };
        await using (var db = Create(creator)) { db.Add(row); await db.SaveChangesAsync(); }
        await using var read = Create(null);
        var first = await read.Set<AuditRow>().AsNoTracking().SingleAsync(r => r.Id == row.Id);

        var detached = new AuditRow { Id = row.Id, Name = "c", RowVersion = first.RowVersion };
        await using (var db = Create(editor))
        {
            db.Update(detached);
            await db.SaveChangesAsync();
        }

        var second = await read.Set<AuditRow>().AsNoTracking().SingleAsync(r => r.Id == row.Id);
        Assert.Equal("c", second.Name);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        Assert.Equal(creator, second.CreatedBy);
        Assert.Equal(editor, second.UpdatedBy);
    }
}
