using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Messaging;

[Collection("platform")]
public class OutboxCaptureTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private sealed record Who(Guid? TenantId, Guid? UserId) : ITenantContext;

    private sealed record Corr(Guid CorrelationId) : ICorrelationContext;

    private sealed record DealPayload(string DealNumber, Guid DealId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private PlatformDbContext As(Guid? tenant, ICorrelationContext? corr = null) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).Options,
            new Who(tenant, null), null, corr);

    private static Deal NewDeal(Guid t, Guid r) =>
        new() { TenantId = t, RooftopId = r, DealNumber = "D-" + Unique(), Type = DealType.Retail, Status = DealStatus.Quote };

    private async Task<(Guid Tenant, Guid Rooftop)> TenantAsync() => await TestData.SeedTenantAsync(Sql, "Outbox " + Unique());

    [Fact]
    public async Task Enqueued_message_commits_with_business_change()
    {
        var (t, r) = await TenantAsync();
        var deal = NewDeal(t, r);
        await using (var db = As(t))
        {
            db.Add(deal);
            db.Outbox.Enqueue("sales.deal.created", new DealPayload(deal.DealNumber, deal.Id), r);
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        Assert.True(await read.Set<Deal>().AnyAsync(d => d.Id == deal.Id));
        var m = await read.Set<OutboxMessage>().SingleAsync();
        Assert.Equal(t, m.TenantId);
        Assert.Equal("sales.deal.created", m.RoutingKey);
        Assert.Equal("sales.deal.created", m.Type);
        Assert.Equal(r, m.RooftopId);
        Assert.Null(m.DispatchedAt);
        Assert.Equal(DateTimeKind.Utc, m.OccurredAt.Kind);
        Assert.True(Math.Abs((DateTime.UtcNow - m.OccurredAt).TotalMinutes) < 5);
        var root = JsonDocument.Parse(m.PayloadJson).RootElement;
        Assert.Equal(deal.DealNumber, root.GetProperty("dealNumber").GetString());
        Assert.Equal(deal.Id, root.GetProperty("dealId").GetGuid());
    }

    [Fact]
    public async Task Rolled_back_transaction_leaves_no_outbox_row()
    {
        var (t, r) = await TenantAsync();
        var deal = NewDeal(t, r);
        await using (var db = As(t))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Add(deal);
            db.Outbox.Enqueue("sales.deal.created", new DealPayload(deal.DealNumber, deal.Id), r);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }

        await using var read = As(t);
        Assert.Empty(await read.Set<OutboxMessage>().ToListAsync());
        Assert.False(await read.Set<Deal>().AnyAsync(d => d.Id == deal.Id));
    }

    [Fact]
    public async Task Enqueue_without_tenant_throws()
    {
        await using var db = As(null);
        Assert.Throws<InvalidOperationException>(() => db.Outbox.Enqueue("sales.deal.created", new { A = 1 }));
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("sales.deal")]
    [InlineData("Sales.deal.created")]
    [InlineData("unknown.deal.created")]
    [InlineData("sales.deal.created.extra")]
    [InlineData("sales.deal.created\n")]
    [InlineData("sales.deal-x.created")]
    public async Task Invalid_routing_key_throws(string key)
    {
        var (t, _) = await TenantAsync();
        await using var db = As(t);
        Assert.Throws<ArgumentException>(() => db.Outbox.Enqueue(key, new { A = 1 }));
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Fact]
    public async Task Correlation_id_flows_from_context()
    {
        var (t, _) = await TenantAsync();
        var id = Guid.NewGuid();
        await using (var db = As(t, new Corr(id)))
        {
            db.Outbox.Enqueue("platform.test.happened", new { A = 1 });
            db.Outbox.Enqueue("platform.test.happened", new { A = 2 });
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        Assert.All(await read.Set<OutboxMessage>().ToListAsync(), m => Assert.Equal(id, m.CorrelationId));
    }

    [Fact]
    public async Task Without_correlation_context_one_id_is_shared_per_context_instance()
    {
        var (t, _) = await TenantAsync();
        await using var db = As(t);
        db.Outbox.Enqueue("platform.test.happened", new { A = 1 });
        db.Outbox.Enqueue("platform.test.happened", new { A = 2 });
        var ids = db.ChangeTracker.Entries<OutboxMessage>().Select(e => e.Entity.CorrelationId).Distinct().ToList();
        Assert.NotEqual(Guid.Empty, Assert.Single(ids));
    }
}
