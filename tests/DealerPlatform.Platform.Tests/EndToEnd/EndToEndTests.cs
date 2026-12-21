using System.Diagnostics;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Messaging;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Platform.Tests.Realtime;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DealerPlatform.Platform.Tests.EndToEnd;

/// <summary>
/// The whole event path, in-process over the shared containers: an API-side context (dp_app, tenant A) enqueues an event in its
/// transaction → the Workers host's outbox relay (dp_relay) publishes it → RabbitMQ → the realtime handler (ConsumerHost) →
/// Redis backplane → the API's notifications hub → a SignalR client signed in as a user of tenant A.
/// "Receives nothing" is checked without a fixed sleep: a later marker event for the other client is awaited (events are relayed
/// and consumed in order), then a short bounded grace period covers cross-channel reordering on the backplane.
/// </summary>
[Collection("platform")]
public sealed class EndToEndTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);

    /// <summary>The database library's categories for a commit or connection open cancelled by the stop (Task 2 review W-m1): never Database.Command.</summary>
    private static readonly HashSet<string> StopCancellationCategories = new(StringComparer.Ordinal)
    {
        "Microsoft.EntityFrameworkCore.Database.Transaction",
        "Microsoft.EntityFrameworkCore.Database.Connection",
    };

    private readonly ApiFactory _api = new(platform);
    private readonly CapturingLoggerProvider _workerLogs = new();

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "E2E " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    /// <summary>A Workers host on the fixture's containers and the API factory's Redis environment (the backplane prefix must match).</summary>
    private IHost BuildWorkers()
    {
        var builder = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
            ["ConnectionStrings:App"] = Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = Sql.SchedulerConnectionString,
            ["ConnectionStrings:KillSwitch"] = Sql.KillSwitchConnectionString,
            // Plan 4 Task 15: outside Development the Workers choose their KEK at startup, as the API does (the run's test KEK, explicitly allowed).
            ["Security:Kek:Provider"] = "Local",
            ["Security:AllowLocalKek"] = "true",
            ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["RabbitMq:ClientName"] = "e2e-workers",
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = _api.RedisEnvironment,
            ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["OutboxRelay:PollInterval"] = "00:00:00.200",
        });
        builder.Logging.AddProvider(_workerLogs);
        return builder.Build();
    }

    private async Task<IHost> StartWorkersAsync()
    {
        var host = BuildWorkers();
        await host.StartAsync();
        await WaitForConsumerAsync(minimum: 1);
        return host;
    }

    /// <summary>Waits until <c>dp.realtime</c> has at least (or, with <paramref name="exactly"/>, exactly) this many consumers.</summary>
    private async Task WaitForConsumerAsync(uint minimum = 0, uint? exactly = null)
    {
        var factory = new ConnectionFactory { Uri = new Uri(platform.Rabbit.AmqpUri) };
        await using var connection = await factory.CreateConnectionAsync();
        var deadline = DateTime.UtcNow + Window;
        while (true)
        {
            uint consumers = 0;
            try
            {
                await using var channel = await connection.CreateChannelAsync();
                consumers = (await channel.QueueDeclarePassiveAsync("dp.realtime")).ConsumerCount;
            }
            catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
            {
                // The queue does not exist yet.
            }
            if (exactly is { } n ? consumers == n : consumers >= minimum)
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"dp.realtime has {consumers} consumers.");
            await Task.Delay(50);
        }
    }

    /// <summary>As the API does: the tenant's dp_app context enqueues in its transaction, then commits or rolls back.</summary>
    private async Task EnqueueAsync(Guid tenantId, string routingKey, object payload, bool commit = true)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Outbox.Enqueue(routingKey, payload);
        await db.SaveChangesAsync();
        if (commit)
            await tx.CommitAsync();
        else
            await tx.RollbackAsync();
    }

    private static Func<Notification, bool> Lead(Guid leadId) => n => n.Type.StartsWith("crm.lead.", StringComparison.Ordinal) && n.Guid("leadId") == leadId;

    [Fact]
    public async Task Lead_event_reaches_tenant_clients_within_10_seconds()
    {
        var a = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());
        var b = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());
        await using var clientA = await RealtimeClients.ConnectAsync(_api, a.Cookies);
        await using var clientB = await RealtimeClients.ConnectAsync(_api, b.Cookies);
        await RealtimeClients.WaitForGroupsAsync(platform,
            NotificationsHub.TenantGroup(a.TenantId), NotificationsHub.UserGroup(a.UserId), NotificationsHub.TenantGroup(b.TenantId), NotificationsHub.UserGroup(b.UserId));
        using var workers = await StartWorkersAsync();

        var leadId = Guid.NewGuid();
        var clock = Stopwatch.StartNew();
        await EnqueueAsync(a.TenantId, "crm.lead.assigned",
            new { leadId, assignedUserId = a.UserId, firstName = "Pat", email = "pat@example.test", rooftopId = Guid.NewGuid() });
        var received = await clientA.WaitForAsync(Lead(leadId), Window);
        Assert.True(clock.Elapsed < Window, $"took {clock.Elapsed}");
        // The assignee's personal copy arrives as assigned(type, payload), not as a second notify.
        var personal = await clientA.WaitForAssignedAsync(Lead(leadId), Window);
        Assert.Equal("crm.lead.assigned", personal.Type);
        Assert.False(personal.Payload.TryGetProperty("email", out _));
        Assert.Equal("crm.lead.assigned", received.Type);
        // Identifiers only: no personal data travels to every browser of the tenant.
        Assert.False(received.Payload.TryGetProperty("email", out _));
        Assert.False(received.Payload.TryGetProperty("firstName", out _));
        Assert.Equal(a.UserId, received.Guid("assignedUserId"));

        // A tenant-A event naming tenant B's user as assignee must not reach B; then a marker for B, consumed after it.
        var crossId = Guid.NewGuid();
        await EnqueueAsync(a.TenantId, "crm.lead.assigned", new { leadId = crossId, assignedUserId = b.UserId });
        var markerId = Guid.NewGuid();
        await EnqueueAsync(b.TenantId, "crm.lead.created", new { leadId = markerId });
        await clientB.WaitForAsync(Lead(markerId), Window);
        await clientA.WaitForAsync(Lead(crossId), Window);
        await Task.Delay(Grace);

        Assert.Equal([markerId], clientB.Received.Select(n => n.Guid("leadId")).ToArray());
        // B is named as assignee by a tenant-A event: no personal copy either.
        Assert.Empty(clientB.Assigned);
        Assert.DoesNotContain(clientA.Received, n => Lead(markerId)(n));
        // The assignee gets exactly one notify (tenant group) and one assigned (user group) for the first event.
        Assert.Single(clientA.Received, n => Lead(leadId)(n));
        Assert.Single(clientA.Assigned, n => Lead(leadId)(n));
        Assert.Single(clientA.Received, n => Lead(crossId)(n));
        Assert.DoesNotContain(clientA.Assigned, n => Lead(crossId)(n)); // assigned to B, not to A
    }

    [Fact]
    public async Task Rolled_back_change_sends_nothing()
    {
        var a = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());
        await using var client = await RealtimeClients.ConnectAsync(_api, a.Cookies);
        await RealtimeClients.WaitForGroupsAsync(platform, NotificationsHub.TenantGroup(a.TenantId));
        using var workers = await StartWorkersAsync();

        var rolledBack = Guid.NewGuid();
        await EnqueueAsync(a.TenantId, "crm.lead.created", new { leadId = rolledBack }, commit: false);
        var marker = Guid.NewGuid();
        await EnqueueAsync(a.TenantId, "crm.lead.created", new { leadId = marker });
        await client.WaitForAsync(Lead(marker), Window);
        await Task.Delay(Grace);

        Assert.DoesNotContain(client.Received, n => Lead(rolledBack)(n));
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, a.TenantId);
        Assert.Equal(0, (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.OutboxMessage WHERE TenantId = @t AND PayloadJson LIKE @p",
            ("@t", a.TenantId), ("@p", "%" + rolledBack + "%")))!);
    }

    [Fact]
    public async Task Workers_host_starts_and_stops_cleanly()
    {
        var t = await TenantAsync();
        var host = BuildWorkers();
        await host.StartAsync();
        await WaitForConsumerAsync(minimum: 1);

        // The relay runs: a committed event is dispatched.
        var leadId = Guid.NewGuid();
        await EnqueueAsync(t, "crm.lead.created", new { leadId });
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
        {
            var deadline = DateTime.UtcNow + Window;
            while (await Db.ScalarAsync(admin, "SELECT DispatchedAt FROM platform.OutboxMessage WHERE TenantId = @t AND PayloadJson LIKE @p",
                       ("@t", t), ("@p", "%" + leadId + "%")) is null)
            {
                Assert.True(DateTime.UtcNow < deadline, "the relay did not dispatch the event");
                await Task.Delay(50);
            }
        }

        // Work the stop cancels (a message or job mid-transaction) is a clean stop for the host (left unsettled, redelivered or run again),
        // but the database library logs its own cancelled commit or connection open at Error ("An error occurred using a transaction.",
        // without the exception). Only those two categories (Transaction and Connection), logged after the stop began, are tolerated below;
        // Database.Command errors (a real SQL failure such as a deadlock or a constraint violation) still fail the test.
        var beforeStop = _workerLogs.Entries.Count;
        var clock = Stopwatch.StartNew();
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            await host.StopAsync(stop.Token);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"stop took {clock.Elapsed}");
        host.Dispose();
        await WaitForConsumerAsync(exactly: 0);

        // The shared dp.realtime queue may hold other tests' events; parking one of those is about that message, not the host.
        var errors = _workerLogs.Entries
            .Where((e, index) => e.Level >= LogLevel.Error && !e.Message.StartsWith("MessageParked", StringComparison.Ordinal)
                && !(index >= beforeStop && StopCancellationCategories.Contains(e.Category)))
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Category + ": " + e.Message + " " + e.Exception)));
        Assert.Contains(_workerLogs.Entries, e => e.Category == typeof(IntegrationEvent).Namespace + ".Consumers.ConsumerHost" || e.Category.EndsWith("Lifetime", StringComparison.Ordinal));
    }
}
