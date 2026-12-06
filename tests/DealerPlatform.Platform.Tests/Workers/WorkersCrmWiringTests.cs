using DealerPlatform.Caching;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Workers;
using DealerPlatform.Workers.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Workers;

/// <summary>
/// Plan 3 Task 7 fix round 1: the real Workers service provider (ValidateOnBuild + ValidateScopes, as WorkersHost.CreateBuilder sets)
/// resolves the CRM handlers, and its ITenantSettingsCache reads a rooftop setting through the real tenant-bound context factory
/// (the tenant SESSION_CONTEXT is applied, so RLS returns the row).
/// </summary>
[Collection("platform")]
public sealed class WorkersCrmWiringTests(PlatformFixture platform)
{
    private IHost Build() => WorkersHost.CreateBuilder([], new Dictionary<string, string?>
    {
        ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
        ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
        ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
        ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
        ["RabbitMq:ClientName"] = "wiring-" + Guid.NewGuid().ToString("N")[..8],
        ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
        ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..12],
        ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
        ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
    }).Build();

    [Fact]
    public async Task Workers_provider_resolves_crm_handlers_and_reads_rooftop_settings_as_the_tenant()
    {
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(platform.Sql, "Wiring " + Guid.NewGuid().ToString("N")[..8]);
        await using (var db = TenantScope.Create(platform.Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = LeadProcessor.SlaSettingKey, Value = "45" });
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = rooftopId, Key = LeadProcessor.SlaSettingKey, Value = "25" });
            await db.SaveChangesAsync();
        }

        using var host = Build(); // ValidateOnBuild: every registration's dependencies resolve.

        var consumers = host.Services.GetServices<IIntegrationEventHandler>().ToList();
        var leads = Assert.Single(consumers.OfType<LeadReceivedHandler>());
        Assert.Equal("crm-leads", leads.Name);
        var realtime = Assert.Single(consumers.OfType<RealtimeNotificationHandler>());
        // R25: the realtime layer never subscribes to crm.lead.received (personal data in the payload).
        Assert.Equal(["crm:crm.lead.created", "crm:crm.lead.assigned", "crm:crm.lead.unassigned", "crm:crm.lead.sla_breached"],
            realtime.Bindings.Where(b => b.StartsWith("crm:crm.lead.", StringComparison.Ordinal)));
        Assert.DoesNotContain(realtime.Bindings, b => b.Contains("crm.lead.*", StringComparison.Ordinal) || b.EndsWith("received", StringComparison.Ordinal));
        Assert.NotNull(host.Services.GetRequiredService<LeadProcessor>());
        // Task 11: outbound messages have their own consumer; the realtime layer binds no crm.message.* key (bodies, recipients).
        var messages = Assert.Single(consumers.OfType<MessageQueuedHandler>());
        Assert.Equal("crm-messages", messages.Name);
        Assert.Equal(["crm:crm.message.queued"], messages.Bindings);
        Assert.DoesNotContain(realtime.Bindings, b => b.Contains("crm.message", StringComparison.Ordinal) || b == "crm:#" || b == "crm:crm.#"
            || b == "crm:*.*.*" || b == "crm:crm.*.*");

        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(tenantId, Guid.NewGuid());
            var jobs = scope.ServiceProvider.GetServices<IScheduledJobHandler>().ToList();
            Assert.Single(jobs.OfType<LeadSlaJobHandler>());
            Assert.Single(jobs.OfType<LeadReconcileJobHandler>());
            Assert.Equal("crm.message.send", Assert.Single(jobs.OfType<MessageSendJobHandler>()).Kind);
            Assert.Equal(jobs.Count, jobs.Select(j => j.Kind).Distinct(StringComparer.Ordinal).Count());
            Assert.IsType<SqlJobScheduler>(scope.ServiceProvider.GetRequiredService<IJobScheduler>());
        }

        // The context factory binds the tenant: SESSION_CONTEXT is set, so RLS shows the tenant's rows.
        await using (var bound = host.Services.GetRequiredService<Func<Guid, PlatformDbContext>>()(tenantId))
            Assert.Equal(2, await bound.Set<TenantSetting>().CountAsync(s => s.Key == LeadProcessor.SlaSettingKey));

        var snapshot = await host.Services.GetRequiredService<ITenantSettingsCache>().GetAsync(tenantId, default);
        Assert.Equal("25", snapshot.Setting(LeadProcessor.SlaSettingKey, rooftopId));
        Assert.Equal("45", snapshot.Setting(LeadProcessor.SlaSettingKey));
    }
}
