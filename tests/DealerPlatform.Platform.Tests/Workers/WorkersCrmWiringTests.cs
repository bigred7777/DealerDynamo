using DealerPlatform.Caching;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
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
    private IHost Build() => Builder([], killSwitch: true).Build();

    /// <summary>The host's builder; <paramref name="killSwitch"/> false leaves <c>ConnectionStrings:KillSwitch</c> out.</summary>
    private HostApplicationBuilder Builder(string[] args, bool killSwitch) => WorkersHost.CreateBuilder(args, new Dictionary<string, string?>
    {
        ["ConnectionStrings:KillSwitch"] = killSwitch ? platform.Sql.KillSwitchConnectionString : null,
        // Plan 4 Task 15: outside Development the Workers choose their KEK at startup, as the API does (the run's test KEK, explicitly allowed).
        ["Security:Kek:Provider"] = "Local",
        ["Security:AllowLocalKek"] = "true",
        ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
        ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
        ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
        ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
        ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
        ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
        ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
        ["RabbitMq:ClientName"] = "wiring-" + Guid.NewGuid().ToString("N")[..8],
        ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
        ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..12],
        ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
        ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
    });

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
        // (Task 12 narrowed "ends with received" to the lead event: crm.message.received is an ids-only UI event and IS bound.)
        Assert.DoesNotContain(realtime.Bindings, b => b.Contains("crm.lead.*", StringComparison.Ordinal) || b.EndsWith("crm.lead.received", StringComparison.Ordinal));
        Assert.NotNull(host.Services.GetRequiredService<LeadProcessor>());
        Assert.IsType<ProcessEnrollmentStopper>(host.Services.GetRequiredService<IEnrollmentStopper>()); // Task 13
        // Task 11: outbound messages have their own consumer. Task 12: the realtime layer binds exactly crm.message.received and
        // crm.revocation.flagged (ids only) by name; never crm.message.queued, a crm.message.* / crm.sms.* wildcard or
        // crm.sms.system_reply (it carries the recipient number), and no crm-wide wildcard.
        var messages = Assert.Single(consumers.OfType<MessageQueuedHandler>());
        Assert.Equal("crm-messages", messages.Name);
        Assert.Equal(["crm:crm.message.queued"], messages.Bindings);
        Assert.Equal(["crm:crm.message.received"], realtime.Bindings.Where(b => b.Contains("crm.message", StringComparison.Ordinal)));
        Assert.Contains("crm:crm.revocation.flagged", realtime.Bindings);
        Assert.Contains("crm:crm.revocation.escalated", realtime.Bindings); // fix round 1 (U6)
        Assert.Contains("crm:crm.showroom.*", realtime.Bindings); // Task 14 (ids only)
        Assert.Contains("crm:crm.upqueue.*", realtime.Bindings);
        Assert.Contains("crm:crm.appointment.*", realtime.Bindings); // Task 15 (ids only)
        Assert.Contains("crm:crm.usage.threshold", realtime.Bindings); // Plan 4 Task 7 (rooftop id, channel, threshold)
        Assert.DoesNotContain(realtime.Bindings, b => b.Contains("crm.sms", StringComparison.Ordinal) || b.Contains('*') && b.StartsWith("crm:crm.message", StringComparison.Ordinal)
            || b == "crm:#" || b == "crm:crm.#" || b == "crm:*.*.*" || b == "crm:crm.*.*" || b == "crm:crm.revocation.*");
        var system = Assert.Single(consumers.OfType<SystemSmsHandler>());
        Assert.Equal(("crm-system-sms", "crm:crm.sms.system_reply"), (system.Name, Assert.Single(system.Bindings)));
        // Plan 4 Task 11: the suppression sync after a Written email opt-in (ids only; never bound by the realtime layer).
        var suppression = Assert.Single(consumers.OfType<EmailSuppressionSyncHandler>());
        Assert.Equal(("crm-email-suppression", "crm:crm.email.suppression_sync"), (suppression.Name, Assert.Single(suppression.Bindings)));
        // User decision 5 (review fix round 1, I2): a staff clear lifts only the bounce suppression (ids only).
        var bounceClear = Assert.Single(consumers.OfType<EmailBounceClearHandler>());
        Assert.Equal(("crm-email-bounce-clear", "crm:crm.email.bounce_clear"), (bounceClear.Name, Assert.Single(bounceClear.Bindings)));
        Assert.DoesNotContain(realtime.Bindings, b => b.Contains("crm.email", StringComparison.Ordinal));
        // The SendGrid adapter is registered keyed (not resolved here: it needs the host's key-encryption key for its secret reader).
        Assert.True(host.Services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceProviderIsKeyedService>()
            .IsKeyedService(typeof(DealerPlatform.Crm.Messaging.IEmailProvider), DealerPlatform.Data.Integration.ProviderKind.SendGrid));

        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(tenantId, Guid.NewGuid());
            var jobs = scope.ServiceProvider.GetServices<IScheduledJobHandler>().ToList();
            Assert.Single(jobs.OfType<LeadSlaJobHandler>());
            Assert.Single(jobs.OfType<LeadReconcileJobHandler>());
            Assert.Equal("crm.lead.release_held", Assert.Single(jobs.OfType<DealerPlatform.Crm.Intake.HeldLeadReleaseJobHandler>()).Kind); // Plan 5 Task 4
            Assert.Equal("crm.message.send", Assert.Single(jobs.OfType<MessageSendJobHandler>()).Kind);
            Assert.Equal("crm.revocation.autoconvert", Assert.Single(jobs.OfType<RevocationAutoConvertJobHandler>()).Kind);
            Assert.Equal("crm.process.step", Assert.Single(jobs.OfType<ProcessStepJobHandler>()).Kind); // Task 13
            Assert.Equal("crm.appointment.reminder", Assert.Single(jobs.OfType<AppointmentReminderJobHandler>()).Kind); // Task 15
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

    /// <summary>
    /// Plan 4 Task 8 fix round 1 (M9): without <c>ConnectionStrings:KillSwitch</c> the host refuses to start outside Development/Test, naming
    /// the setting; in Development it starts, and the kill switch's context factory throws a clear error (the job fails and is retried).
    /// </summary>
    [Fact]
    public void Kill_switch_login_is_required_outside_development_and_its_factory_throws_without_it()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Builder(["--environment=Staging"], killSwitch: false));
        Assert.Contains("'ConnectionStrings:KillSwitch'", e.Message, StringComparison.Ordinal);

        using var host = Builder(["--environment=Development"], killSwitch: false).Build();
        var factory = host.Services.GetRequiredService<KillSwitchContexts>();
        var thrown = Assert.Throws<InvalidOperationException>(() => factory.Open(Guid.NewGuid()));
        Assert.Contains("'KillSwitch'", thrown.Message, StringComparison.Ordinal);

        using var configured = Build();
        using var db = configured.Services.GetRequiredService<KillSwitchContexts>().Open(Guid.NewGuid());
        Assert.NotNull(db);
    }
}
