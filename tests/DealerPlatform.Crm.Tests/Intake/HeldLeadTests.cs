using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Intake;

/// <summary>
/// Plan 5 Task 4: a Suspended dealer's leads are stored <c>Held</c> (no event, no reconcile job), a lead in flight at suspension is held
/// by the consumer, the reconciler ignores held rows, and <see cref="HeldLeadReleaseJobHandler"/> releases them in arrival order once
/// the dealer is active again (scheduled by <c>POST /ops/tenants/{id}/status</c>).
/// </summary>
[Collection("platform")]
public sealed class HeldLeadTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly LeadIntake Intake = new(TimeProvider.System);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string>(), [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private static LeadReceivedHandler ReceivedHandler() =>
        CrmTestData.LeadReceivedHandler(new LeadProcessor(new CustomerService(TimeProvider.System), new LeadRouter(),
            new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance), new FakeSettings(),
            TimeProvider.System, NullLogger<LeadProcessor>.Instance), new FakeSettings());

    private static LeadReceived Lead(Guid rooftopId, string email) =>
        new(LeadReceived.CurrentVersion, Guid.Empty, rooftopId, "AutoTrader", LeadSourceCategory.Internet, LeadType.Sales, ProviderLeadId: null,
            new LeadPerson("Pat", "Doe", email, null, "02134"), new DesiredVehicle(2025, "Hondo", "Civix", null, null, null, true),
            TradeIn: null, Comments: null, FormSubmissionId: null, Consent: null, ReceivedAt: null);

    private static string UniqueEmail() => $"held{Guid.NewGuid():N}@x.example";

    private async Task<IntakeResult> AcceptAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var raw = Encoding.UTF8.GetBytes($"<adf><prospect><id>{Guid.NewGuid()}</id></prospect></adf>");
        return await Intake.AcceptAsync(db, new IntakeInput(rooftopId, "adf", "adf-http", raw, Lead(rooftopId, UniqueEmail()), null, null), Ct);
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<DealerPlatform.Data.PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private Task<List<OutboxMessage>> ReceivedEventsAsync(Guid tenantId) => ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking()
        // The relay's order (OccurredAt, TenantId, Id); one tenant here. Ordered in SQL, so Id compares as uniqueidentifier.
        .Where(m => m.RoutingKey == CrmEvents.LeadReceived).OrderBy(m => m.OccurredAt).ThenBy(m => m.Id).ToListAsync());

    private Task<List<LeadRawPayload>> RawAsync(Guid tenantId) => ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().ToListAsync());

    /// <summary>Raw SQL as dp_app in the tenant's session (crm rows are behind RLS).</summary>
    private async Task<List<object?[]>> TenantQueryAsync(Guid tenantId, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        return await Db.QueryAsync(conn, sql, args);
    }

    private async Task TenantExecAsync(Guid tenantId, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await Db.ExecAsync(conn, sql, args);
    }

    private async Task<List<(string Kind, Guid RefId, DateTime DueAt, DateTime? CompletedAt)>> JobsAsync(Guid tenantId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT Kind, RefId, DueAt, CompletedAt FROM platform.ScheduledJob WHERE TenantId = @t ORDER BY Kind, RefId", ("@t", tenantId)))
        .Select(r => ((string)r[0]!, (Guid)r[1]!, (DateTime)r[2]!, (DateTime?)r[3])).ToList();

    private async Task<bool> ReleasePendingAsync(Guid tenantId) =>
        (await JobsAsync(tenantId)).Any(j => j.Kind == CrmEvents.ReleaseHeldLeadsJob && j.RefId == tenantId && j.CompletedAt is null);

    private static IntegrationEvent Envelope(OutboxMessage row) =>
        new(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId, row.OccurredAt,
            JsonDocument.Parse(row.PayloadJson).RootElement.Clone());

    /// <summary>Runs the consumer over one outbox row as ConsumerHost does (its transaction, the handler, save, commit).</summary>
    private async Task HandleReceivedAsync(Guid tenantId, OutboxMessage row, LeadReceivedHandler handler)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(Envelope(row), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>
    /// Runs the release job as SchedulerHost does: the job is marked complete as the host would after the run (here first, so a
    /// reschedule inside the run, which revives the row, is visible afterwards), then the handler in a transaction, save, commit.
    /// Returns whether the job is pending again (it rescheduled itself).
    /// </summary>
    private async Task<bool> RunReleaseAsync(Guid tenantId, ILogger<HeldLeadReleaseJobHandler>? logger = null)
    {
        await Db.ExecAsync(Sql.AdminConnectionString,
            "UPDATE platform.ScheduledJob SET CompletedAt = SYSUTCDATETIME(), LeaseUntil = NULL WHERE TenantId = @t AND Kind = @k AND RefId = @t",
            ("@t", tenantId), ("@k", CrmEvents.ReleaseHeldLeadsJob));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new HeldLeadReleaseJobHandler(TimeProvider.System, logger ?? NullLogger<HeldLeadReleaseJobHandler>.Instance).HandleAsync(
                new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.ReleaseHeldLeadsJob, tenantId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        return await ReleasePendingAsync(tenantId);
    }

    private async Task RunReconcileAsync(Guid tenantId, Guid rawId, ILogger<LeadReconcileJobHandler> logger)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await new LeadReconcileJobHandler(TimeProvider.System, logger).HandleAsync(
            new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.ReconcileJob, rawId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task SetStatusThroughOpsAsync(Operator op, Guid tenantId, TenantStatus status)
    {
        var response = await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/status", new { status = status.ToString(), reason = "Held lead test" });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"expected 204, got {(int)response.StatusCode}: {body}");
    }

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Suspended_accept_stores_held_without_event_or_job_and_dedupes()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);

        var raw = Encoding.UTF8.GetBytes($"<adf><prospect><id>{Guid.NewGuid()}</id></prospect></adf>");
        var input = new IntakeInput(a, "adf", "adf-http", raw, Lead(a, UniqueEmail()), null, null);
        IntakeResult first;
        await using (var db = TenantScope.Create(Sql, tenantId))
            first = await Intake.AcceptAsync(db, input, Ct);

        Assert.Equal((LeadRawPayloadStatus.Held, false), (first.Status, first.AlreadyReceived));
        Assert.Null(first.Lead); // nobody processes a held lead now
        var row = Assert.Single(await RawAsync(tenantId));
        Assert.Equal(LeadRawPayloadStatus.Held, row.ProcessingStatus);
        Assert.NotNull(row.ParsedJson); // kept for the release
        Assert.Empty(await ReceivedEventsAsync(tenantId));
        Assert.Empty(await JobsAsync(tenantId));

        // A resend is AlreadyReceived and still Held; an unparseable lead is Rejected as before.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var again = await Intake.AcceptAsync(db, input, Ct);
            Assert.Equal((first.RawPayloadId, true, LeadRawPayloadStatus.Held), (again.RawPayloadId, again.AlreadyReceived, again.Status));
            var rejected = await Intake.AcceptAsync(db, new IntakeInput(a, "adf", "adf-http", Encoding.UTF8.GetBytes("<adf><broken"), null, "xml", null), Ct);
            Assert.Equal(LeadRawPayloadStatus.Rejected, rejected.Status);
        }
        Assert.Equal(2, (await RawAsync(tenantId)).Count);
        Assert.Empty(await ReceivedEventsAsync(tenantId));
    }

    [Fact]
    public async Task Lead_in_flight_at_suspension_is_held_not_processed()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        var accepted = await AcceptAsync(tenantId, a);
        Assert.Equal(LeadRawPayloadStatus.Received, accepted.Status);
        var evt = Assert.Single(await ReceivedEventsAsync(tenantId));

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var handler = ReceivedHandler();
        await HandleReceivedAsync(tenantId, evt, handler);

        Assert.Equal(LeadRawPayloadStatus.Held, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));

        // A redelivery while still suspended changes nothing.
        await HandleReceivedAsync(tenantId, evt, handler);
        Assert.Equal(LeadRawPayloadStatus.Held, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);

        // Reactivated and released: processed once.
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        Assert.False(await RunReleaseAsync(tenantId));
        Assert.Equal(LeadRawPayloadStatus.Received, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        var events = await ReceivedEventsAsync(tenantId);
        Assert.Equal(2, events.Count);
        foreach (var e in events)
            await HandleReceivedAsync(tenantId, e, handler);
        Assert.Equal(LeadRawPayloadStatus.Processed, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        Assert.Equal(accepted.RawPayloadId, (await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync())).RawPayloadId);
    }

    [Fact]
    public async Task Reconciler_ignores_held()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        // One lead held by the consumer after its reconcile job was scheduled, one held at intake.
        var inFlight = await AcceptAsync(tenantId, a);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        await HandleReceivedAsync(tenantId, Assert.Single(await ReceivedEventsAsync(tenantId)), ReceivedHandler());
        var atIntake = await AcceptAsync(tenantId, a);
        Assert.Equal(LeadRawPayloadStatus.Held, atIntake.Status);
        var jobsBefore = await JobsAsync(tenantId);

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var logger = factory.CreateLogger<LeadReconcileJobHandler>();
        for (var i = 0; i < 3; i++)
        {
            await RunReconcileAsync(tenantId, inFlight.RawPayloadId, logger);
            await RunReconcileAsync(tenantId, atIntake.RawPayloadId, logger);
        }

        Assert.Single(await ReceivedEventsAsync(tenantId)); // only intake's original event of the in-flight lead
        Assert.Equal(jobsBefore, await JobsAsync(tenantId)); // nothing rescheduled
        Assert.All(await RawAsync(tenantId), r => Assert.Equal((LeadRawPayloadStatus.Held, 0), (r.ProcessingStatus, r.ReconcileAttempts)));
        Assert.DoesNotContain(capture.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Held_leads_release_once_in_order()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Held");
        var op = await OperatorAsync();
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Suspended);
        Assert.Empty(await JobsAsync(tenantId)); // a change to Suspended schedules nothing

        var held = new List<Guid>();
        for (var i = 0; i < 450; i++)
        {
            var r = await AcceptAsync(tenantId, i % 2 == 0 ? a : b);
            Assert.Equal(LeadRawPayloadStatus.Held, r.Status);
            held.Add(r.RawPayloadId);
        }
        Assert.Empty(await ReceivedEventsAsync(tenantId));

        // Reactivated through the ops endpoint: the release job is scheduled (refId = tenant) in the same success path.
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Active);
        Assert.True(await ReleasePendingAsync(tenantId));

        // Run until idle while two more leads arrive (they are active-tenant leads: Received with their own events).
        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(x => x.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var logger = factory.CreateLogger<HeldLeadReleaseJobHandler>();
        var fresh = new List<Guid>();
        var runs = 0;
        bool pending;
        do
        {
            pending = await RunReleaseAsync(tenantId, logger);
            runs++;
            if (runs <= 2)
            {
                var r = await AcceptAsync(tenantId, a);
                Assert.Equal(LeadRawPayloadStatus.Received, r.Status);
                fresh.Add(r.RawPayloadId);
            }
            Assert.True(runs < 10, "the release never went idle");
        }
        while (pending);
        Assert.Equal(3, runs); // 200 + 200 + 50
        Assert.False(await RunReleaseAsync(tenantId)); // idle: nothing more to do, not rescheduled

        // Every held lead has exactly one released event, plus intake's one for each fresh lead; released in (ReceivedAt, Id) order.
        var raws = await RawAsync(tenantId);
        Assert.DoesNotContain(raws, r => r.ProcessingStatus == LeadRawPayloadStatus.Held);
        var events = await ReceivedEventsAsync(tenantId);
        Assert.Equal(452, events.Count);
        var eventRaw = events.Select(e => JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("rawPayloadId").GetGuid()).ToList();
        Assert.Equal(452, eventRaw.Distinct().Count());
        // SQL Server's ORDER BY ReceivedAt, Id (Guid.CompareTo does not order as uniqueidentifier does).
        var expected = (await TenantQueryAsync(tenantId, "SELECT Id FROM crm.LeadRawPayload WHERE TenantId = @t ORDER BY ReceivedAt, Id", ("@t", tenantId)))
            .Select(r => (Guid)r[0]!).Where(held.Contains).ToList();
        Assert.Equal(450, expected.Count);
        Assert.Equal(expected, eventRaw.Where(held.Contains).ToList());
        // Each released lead also got its reconcile safety net.
        var reconcile = (await JobsAsync(tenantId)).Where(j => j.Kind == CrmEvents.ReconcileJob).Select(j => j.RefId).ToHashSet();
        Assert.True(held.Concat(fresh).All(reconcile.Contains));

        // Processed exactly once each.
        var handler = ReceivedHandler();
        foreach (var e in events)
            await HandleReceivedAsync(tenantId, e, handler);
        Assert.All(await RawAsync(tenantId), r => Assert.Equal(LeadRawPayloadStatus.Processed, r.ProcessingStatus));
        var leadRaws = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().Select(l => l.RawPayloadId!.Value).ToListAsync());
        Assert.Equal(452, leadRaws.Count);
        Assert.Equal(held.Concat(fresh).Order(), leadRaws.Order());

        // Logs carry ids and counts only.
        Assert.DoesNotContain(capture.Entries, e => e.AllText.Contains("@x.example", StringComparison.OrdinalIgnoreCase) || e.AllText.Contains("Pat", StringComparison.Ordinal));

        // Scheduling the release twice is harmless.
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.ScheduledJob SET CompletedAt = SYSUTCDATETIME() WHERE TenantId = @t AND Kind = @k",
            ("@t", tenantId), ("@k", CrmEvents.ReleaseHeldLeadsJob));
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Trial);
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Active);
        Assert.Single(await JobsAsync(tenantId), j => j.Kind == CrmEvents.ReleaseHeldLeadsJob);
        Assert.False(await RunReleaseAsync(tenantId));
        Assert.Equal(452, (await ReceivedEventsAsync(tenantId)).Count);
    }

    [Fact]
    public async Task Release_does_nothing_if_suspended_again()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        var op = await OperatorAsync();
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Suspended);
        for (var i = 0; i < 3; i++)
            await AcceptAsync(tenantId, a);

        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Active);
        Assert.True(await ReleasePendingAsync(tenantId));
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Suspended);

        Assert.False(await RunReleaseAsync(tenantId)); // nothing done, not rescheduled
        Assert.All(await RawAsync(tenantId), r => Assert.Equal(LeadRawPayloadStatus.Held, r.ProcessingStatus));
        Assert.Empty(await ReceivedEventsAsync(tenantId));
        Assert.DoesNotContain(await JobsAsync(tenantId), j => j.Kind == CrmEvents.ReconcileJob);

        // Closed: never released.
        await SetStatusThroughOpsAsync(op, tenantId, TenantStatus.Closed);
        Assert.False(await RunReleaseAsync(tenantId));
        Assert.All(await RawAsync(tenantId), r => Assert.Equal(LeadRawPayloadStatus.Held, r.ProcessingStatus));

        // A refused change (Closed is final) schedules nothing: the release is part of the change's success path only.
        var refused = await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/status", new { status = "Active", reason = "Reopen" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.False(await ReleasePendingAsync(tenantId));
    }

    [Fact]
    public async Task Closed_accept_is_refused_and_stores_nothing()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var input = new IntakeInput(a, "adf", "adf-http", Encoding.UTF8.GetBytes($"<adf><prospect><id>{Guid.NewGuid()}</id></prospect></adf>"),
            Lead(a, UniqueEmail()), null, null);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(LeadRawPayloadStatus.Held, (await Intake.AcceptAsync(db, input, Ct)).Status);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Closed);

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            // A new lead, a resend of the held one, an unparseable one and an inbound message's lead: all refused, nothing stored.
            var fresh = await Intake.AcceptAsync(db, new IntakeInput(a, "adf", "adf-http", Encoding.UTF8.GetBytes("<adf>new</adf>"), Lead(a, UniqueEmail()), null, null), Ct);
            Assert.Equal((true, Guid.Empty, (LeadReceived?)null), (fresh.TenantClosed, fresh.RawPayloadId, fresh.Lead));
            Assert.True((await Intake.AcceptAsync(db, input, Ct)).TenantClosed);
            Assert.True((await Intake.AcceptAsync(db, new IntakeInput(a, "adf", "adf-http", Encoding.UTF8.GetBytes("<adf><broken"), null, "xml", null), Ct)).TenantClosed);
            Assert.True((await Intake.AcceptAsync(db, new IntakeInput(a, "sms", "inbound-sms", Encoding.UTF8.GetBytes("{}"), Lead(a, UniqueEmail()), null, "sms:x"),
                IntakeOptions.InboundMessage, Ct)).TenantClosed);
        }
        Assert.Single(await RawAsync(tenantId));
        Assert.Empty(await ReceivedEventsAsync(tenantId));

        // Manual entry is not gated (staff cannot sign in to a Closed account anyway): stored as today, for its caller to process.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var manual = await Intake.AcceptAsync(db, new IntakeInput(a, "manual", "manual", Encoding.UTF8.GetBytes("{\"m\":1}"), Lead(a, UniqueEmail()), null, null),
                IntakeOptions.Manual, Ct);
            Assert.Equal((false, LeadRawPayloadStatus.Received), (manual.TenantClosed, manual.Status));
            Assert.NotNull(manual.Lead);
        }
    }

    [Fact]
    public async Task Unreadable_held_rows_are_set_aside_without_a_reschedule_loop()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        for (var i = 0; i < HeldLeadReleaseJobHandler.BatchSize + 2; i++)
            await AcceptAsync(tenantId, a);
        // The oldest 201 can no longer be read as a LeadReceived (valid JSON, wrong shape); the newest one is fine.
        await TenantExecAsync(tenantId, """
            UPDATE r SET ParsedJson = N'[]' FROM crm.LeadRawPayload r
            WHERE r.Id IN (SELECT TOP (@n) Id FROM crm.LeadRawPayload WHERE TenantId = @t ORDER BY ReceivedAt, Id)
            """, ("@n", HeldLeadReleaseJobHandler.BatchSize + 1), ("@t", tenantId));
        var good = (await TenantQueryAsync(tenantId,
            "SELECT TOP 1 Id FROM crm.LeadRawPayload WHERE TenantId = @t ORDER BY ReceivedAt DESC, Id DESC", ("@t", tenantId))).Select(r => (Guid)r[0]!).Single();
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(x => x.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var logger = factory.CreateLogger<HeldLeadReleaseJobHandler>();
        var runs = 0;
        while (await RunReleaseAsync(tenantId, logger))
            Assert.True(++runs < 5, "the release never went idle");
        Assert.False(await RunReleaseAsync(tenantId, logger)); // idle

        var raws = await RawAsync(tenantId);
        Assert.DoesNotContain(raws, r => r.ProcessingStatus == LeadRawPayloadStatus.Held);
        var setAside = raws.Where(r => r.Id != good).ToList();
        Assert.Equal(HeldLeadReleaseJobHandler.BatchSize + 1, setAside.Count);
        Assert.All(setAside, r => Assert.Equal((LeadRawPayloadStatus.Rejected, HeldLeadReleaseJobHandler.UnreadableReason), (r.ProcessingStatus, r.RejectReason)));
        Assert.Equal(LeadRawPayloadStatus.Received, raws.Single(r => r.Id == good).ProcessingStatus);
        var released = Assert.Single(await ReceivedEventsAsync(tenantId));
        Assert.Equal(good, JsonDocument.Parse(released.PayloadJson).RootElement.GetProperty("rawPayloadId").GetGuid());
        // One warning per unreadable row, ids only.
        var warnings = capture.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(HeldLeadReleaseJobHandler.BatchSize + 1, warnings.Count);
        Assert.All(setAside, r => Assert.Contains(warnings, w => w.AllText.Contains(r.Id.ToString(), StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(capture.Entries, e => e.AllText.Contains("@x.example", StringComparison.OrdinalIgnoreCase) || e.AllText.Contains("Pat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Held_lead_of_an_older_version_is_released_not_set_aside()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Held");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var held = await AcceptAsync(tenantId, a);
        // Held under an older contract version that still deserializes.
        await TenantExecAsync(tenantId, "UPDATE crm.LeadRawPayload SET ParsedJson = JSON_MODIFY(ParsedJson, '$.version', @v) WHERE Id = @id",
            ("@v", LeadReceived.CurrentVersion - 1), ("@id", held.RawPayloadId));
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);

        Assert.False(await RunReleaseAsync(tenantId));

        var row = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((LeadRawPayloadStatus.Received, (string?)null), (row.ProcessingStatus, row.RejectReason));
        var released = Assert.Single(await ReceivedEventsAsync(tenantId));
        var payload = JsonDocument.Parse(released.PayloadJson).RootElement;
        Assert.Equal((held.RawPayloadId, LeadReceived.CurrentVersion - 1), (payload.GetProperty("rawPayloadId").GetGuid(), payload.GetProperty("version").GetInt32()));
    }
}
