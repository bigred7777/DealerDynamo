using Stopwatch = System.Diagnostics.Stopwatch;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 7: lead intake (raw store + dedupe) and lead processing (match, dedupe, create, route, SLA, events).</summary>
[Collection("platform")]
public sealed class LeadProcessingTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] LeadWrite = ["lead.write"];

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- helpers

    /// <summary>Settings cache stand-in: tenant-wide values and per-rooftop overrides (R13).</summary>
    private sealed class FakeSettings(Dictionary<string, string>? tenant = null, Dictionary<Guid, Dictionary<string, string>>? rooftops = null)
        : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(
                TenantStatus.Active, tenant ?? [], [],
                (rooftops ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value)));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private static LeadProcessor Processor(ITenantSettingsCache? settings = null) =>
        new(new CustomerService(TimeProvider.System), new LeadRouter(), new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance),
            settings ?? new FakeSettings(), TimeProvider.System,
            NullLogger<LeadProcessor>.Instance);

    private static readonly LeadIntake Intake = new(TimeProvider.System);

    private static LeadReceived Lead(
        Guid rooftopId, string? email = null, string? phone = null, string? first = "Pat", string? last = "Doe", LeadType type = LeadType.Sales,
        string source = "AutoTrader", Guid? formSubmissionId = null, LeadConsent? consent = null, DateTime? receivedAt = null,
        string? comments = null) =>
        new(LeadReceived.CurrentVersion, Guid.Empty, rooftopId, source, LeadSourceCategory.Internet, type, ProviderLeadId: null,
            new LeadPerson(first, last, email, phone, "02134"), new DesiredVehicle(2025, "Hondo", "Civix", null, null, null, true),
            TradeIn: "2015 Hondo Civix", Comments: comments, formSubmissionId, consent, receivedAt);

    /// <summary>Stores a raw payload for <paramref name="lead"/> (unique bytes unless given) as AcceptAsync does, committed.</summary>
    private async Task<IntakeResult> AcceptAsync(Guid tenantId, LeadReceived? lead, byte[]? raw = null, string? providerLeadId = null,
        string? rejectReason = null, Guid? rooftopId = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        raw ??= Encoding.UTF8.GetBytes($"<adf><prospect><id>{Guid.NewGuid()}</id></prospect></adf>");
        return await Intake.AcceptAsync(db,
            new IntakeInput(rooftopId ?? lead!.RooftopId, "adf", "adf-http", raw, lead, rejectReason, providerLeadId), Ct);
    }

    /// <summary>Intake then processing, each in its own context; ProcessAsync owns its transaction (no ambient one).</summary>
    private async Task<(IntakeResult Intake, ProcessResult Result)> IntakeAndProcessAsync(
        Guid tenantId, LeadReceived lead, LeadProcessor? processor = null)
    {
        var accepted = await AcceptAsync(tenantId, lead);
        Assert.False(accepted.AlreadyReceived);
        Assert.NotNull(accepted.Lead);
        Assert.Equal(accepted.RawPayloadId, accepted.Lead!.RawPayloadId);
        await using var db = TenantScope.Create(Sql, tenantId);
        var result = await (processor ?? Processor()).ProcessAsync(db, accepted.Lead, Ct);
        return (accepted, result);
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private sealed record Outbound(string RoutingKey, Guid? RooftopId, JsonElement Payload);

    private Task<List<Outbound>> OutboxAsync(Guid tenantId, string? routingKey = null) => ReadAsync(tenantId, async db =>
        (await db.Set<OutboxMessage>().AsNoTracking()
            .Where(m => routingKey == null || m.RoutingKey == routingKey)
            .OrderBy(m => m.OccurredAt).ThenBy(m => m.CreatedAt)
            .Select(m => new { m.RoutingKey, m.RooftopId, m.PayloadJson }).ToListAsync())
        .Select(m => new Outbound(m.RoutingKey, m.RooftopId, JsonDocument.Parse(m.PayloadJson).RootElement.Clone())).ToList());

    private static Guid? GuidOf(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetGuid() : null;

    private static string[] PropertyNames(JsonElement payload) => [.. payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private async Task<List<DateTime>> JobDueTimesAsync(Guid tenantId, Guid leadId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", tenantId), ("@k", CrmEvents.FirstResponseDueJob), ("@r", leadId)))
        .Select(r => (DateTime)r[0]!).ToList();

    private async Task<Guid> UserAsync(Guid tenantId, Guid rooftopId)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(await TestPeople.NewAsync(Sql, tenantId, $"u{Guid.NewGuid():N}@example.test", "Rep", UserStatus.Active, id));
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, tenantId, id, LeadWrite, rooftopId);
        return id;
    }

    /// <summary>A rule at <paramref name="rooftopId"/> whose team is <paramref name="rep"/> (and BDC team <paramref name="bdc"/>).</summary>
    private async Task<Guid> RuleAsync(Guid tenantId, Guid rooftopId, Guid rep, Guid? bdc = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var team = new Team { TenantId = tenantId, Name = "Sales " + Guid.NewGuid().ToString("N")[..8], RooftopId = rooftopId };
        db.Add(team);
        db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = rep });
        Team? bdcTeam = null;
        if (bdc is { } b)
        {
            bdcTeam = new Team { TenantId = tenantId, Name = "BDC " + Guid.NewGuid().ToString("N")[..8], RooftopId = rooftopId };
            db.Add(bdcTeam);
            db.Add(new TeamMember { TenantId = tenantId, TeamId = bdcTeam.Id, UserId = b });
        }

        var rule = new LeadRoutingRule
        {
            TenantId = tenantId, RooftopId = rooftopId, Priority = 1, TeamId = team.Id, IsActive = true,
            AlsoAssignBdc = bdcTeam is not null, BdcTeamId = bdcTeam?.Id,
        };
        db.Add(rule);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    // ---------------------------------------------------------------- intake

    [Fact]
    public async Task Intake_stores_raw_once_and_enqueues_received_with_raw_id()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var raw = Encoding.UTF8.GetBytes("<adf><prospect>same bytes " + Guid.NewGuid() + "</prospect></adf>");
        var lead = Lead(a, email: "pat@x.com");

        var first = await AcceptAsync(tenantId, lead, raw);
        var again = await AcceptAsync(tenantId, lead, raw);

        Assert.False(first.AlreadyReceived);
        Assert.True(again.AlreadyReceived);
        Assert.Equal(first.RawPayloadId, again.RawPayloadId);
        Assert.Equal(LeadRawPayloadStatus.Received, first.Status);

        var row = await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().SingleAsync());
        Assert.Equal(first.RawPayloadId, row.Id);
        Assert.Equal("adf", row.Format);
        Assert.Equal("adf-http", row.Source);
        Assert.Equal(LeadRawPayloadStatus.Received, row.ProcessingStatus);
        // Canonical = the exact received bytes: the key is their SHA-256, and the stored text gives them back byte for byte.
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw)), row.DedupeKey);
        Assert.Equal(raw, LeadIntake.DecodePayload(row.Payload));

        var received = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Equal(a, received.RooftopId);
        Assert.Equal(first.RawPayloadId, GuidOf(received.Payload, "rawPayloadId"));

        // A provider lead id wins over the bytes: a resend with other bytes (new timestamp) is the same lead.
        var byId1 = await AcceptAsync(tenantId, lead, providerLeadId: "autotrader:42");
        var byId2 = await AcceptAsync(tenantId, lead, providerLeadId: "autotrader:42");
        Assert.True(byId2.AlreadyReceived);
        Assert.Equal(byId1.RawPayloadId, byId2.RawPayloadId);
        Assert.Equal(LeadIntake.DedupeKey("autotrader:42", []), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("autotrader:42"))));
        Assert.Equal(2, (await OutboxAsync(tenantId, CrmEvents.LeadReceived)).Count);

        // Bytes that are not UTF-8 survive the round trip too.
        byte[] latin1 = [0x3C, 0x61, 0xE9, 0x3E];
        Assert.Equal(latin1, LeadIntake.DecodePayload(LeadIntake.EncodePayload(latin1)));
        var tricky = Encoding.UTF8.GetBytes("base64:not really");
        Assert.Equal(tricky, LeadIntake.DecodePayload(LeadIntake.EncodePayload(tricky)));
    }

    [Fact]
    public async Task Rejected_parse_is_stored_rejected_and_enqueues_nothing()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        byte[] raw = [0xFF, 0xFE, 0x00, 0x01];

        var result = await AcceptAsync(tenantId, lead: null, raw, rejectReason: "encoding", rooftopId: a);

        Assert.False(result.AlreadyReceived);
        Assert.Equal(LeadRawPayloadStatus.Rejected, result.Status);
        Assert.Null(result.Lead);
        var row = await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().SingleAsync(r => r.Id == result.RawPayloadId));
        Assert.Equal(LeadRawPayloadStatus.Rejected, row.ProcessingStatus);
        Assert.Equal("encoding", row.RejectReason);
        Assert.Equal(raw, LeadIntake.DecodePayload(row.Payload));
        Assert.Empty(await OutboxAsync(tenantId));

        // The same broken payload again finds the stored row.
        var again = await AcceptAsync(tenantId, lead: null, raw, rejectReason: "encoding", rooftopId: a);
        Assert.True(again.AlreadyReceived);
        Assert.Equal(result.RawPayloadId, again.RawPayloadId);

        // No parsed lead and no reason is a caller bug.
        await using var db = TenantScope.Create(Sql, tenantId);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Intake.AcceptAsync(db, new IntakeInput(a, "adf", "adf-http", [1, 2, 3], null, null, null), Ct));
    }

    [Fact]
    public async Task Manual_intake_without_enqueue_returns_lead_for_same_transaction_processing()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        var accepted = await Intake.AcceptAsync(db,
            new IntakeInput(a, "manual", "manual", Encoding.UTF8.GetBytes("{\"n\":\"" + Guid.NewGuid() + "\"}"), Lead(a, email: "m@x.com"), null, null),
            IntakeOptions.Manual, Ct);
        var result = await Processor().ProcessAsync(db, accepted.Lead!, Ct);
        await tx.CommitAsync();

        Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
    }

    // ---------------------------------------------------------------- processing (brief tests)

    [Fact]
    public async Task Lead_from_reformatted_phone_matches_existing_customer()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var existing = await CrmTestData.CustomerAsync(Sql, tenantId, "Jo", "Smith", phones: ["+15551234567"]);

        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, phone: "(555) 123-4567", first: "Joanne", last: "SMITH"));

        Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == result.LeadId));
        Assert.Equal(existing, lead.CustomerId);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<CustomerPhone>().CountAsync()));
    }

    [Fact]
    public async Task New_customer_created_with_contact_points_and_form_consent()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var form = Guid.NewGuid();
        var captured = DateTime.UtcNow.AddMinutes(-5);
        var lead = Lead(a, email: " New.Person@X.com ", phone: "555-987-6543", first: "New", last: "Person", formSubmissionId: form,
            consent: new LeadConsent(ContactChannel.Sms, "(555) 987-6543", "I agree to receive texts.", captured), comments: "Call after 5");

        var (accepted, result) = await IntakeAndProcessAsync(tenantId, lead);

        Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
        var row = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == result.LeadId));
        Assert.Equal(LeadStatus.New, row.Status);
        Assert.Equal(accepted.RawPayloadId, row.RawPayloadId);
        Assert.Equal(a, row.RooftopId);
        Assert.Equal((2025, "Hondo", "Civix", "2015 Hondo Civix"), (row.DesiredYear!.Value, row.DesiredMake, row.DesiredModel, row.TradeInDescription));

        var customer = await ReadAsync(tenantId, db => db.Set<Customer>().AsNoTracking().SingleAsync(c => c.Id == row.CustomerId));
        Assert.Equal(("New", "Person", a, false), (customer.FirstName, customer.LastName, customer.PrimaryRooftopId, customer.PossibleDuplicate));
        var email = await ReadAsync(tenantId, db => db.Set<CustomerEmail>().AsNoTracking().SingleAsync(e => e.CustomerId == customer.Id));
        Assert.Equal(("new.person@x.com", true), (email.Address, email.IsPrimary));
        var phone = await ReadAsync(tenantId, db => db.Set<CustomerPhone>().AsNoTracking().SingleAsync(p => p.CustomerId == customer.Id));
        Assert.Equal(("+15559876543", true), (phone.Number, phone.IsPrimary));

        var consent = await ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.CustomerId == customer.Id));
        Assert.Equal((ContactChannel.Sms, "+15559876543", ConsentStatus.OptIn, $"form:{form}"),
            (consent.Channel, consent.ContactPoint, consent.Status, consent.EvidenceRef));
        Assert.True(Math.Abs((consent.CapturedAt - captured).TotalSeconds) < 1, "consent keeps the time it was captured");

        var source = await ReadAsync(tenantId, db => db.Set<LeadSource>().AsNoTracking().SingleAsync());
        Assert.Equal(("AutoTrader", LeadSourceCategory.Internet, source.Id), (source.Name, source.Category, row.LeadSourceId));

        // The comments are on the lead's timeline; nothing about them leaves in an event.
        var note = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(x => x.LeadId == row.Id));
        Assert.Equal((ActivityKind.Note, "Call after 5"), (note.Kind, note.Body));

        var raw = await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().SingleAsync());
        Assert.Equal(LeadRawPayloadStatus.Processed, raw.ProcessingStatus);

        var created = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
        Assert.Equal(["customerId", "formSubmissionId", "leadId", "rooftopId"], PropertyNames(created.Payload));
        Assert.Equal((row.Id, customer.Id, a, form),
            (GuidOf(created.Payload, "leadId")!.Value, GuidOf(created.Payload, "customerId")!.Value, GuidOf(created.Payload, "rooftopId")!.Value,
             GuidOf(created.Payload, "formSubmissionId")!.Value));
        Assert.Equal(a, created.RooftopId);

        // A second lead from the same source reuses it.
        await IntakeAndProcessAsync(tenantId, Lead(a, email: "other@x.com", type: LeadType.Service));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<LeadSource>().CountAsync()));
    }

    [Fact]
    public async Task New_inquiry_within_72h_is_linked_duplicate()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        await RuleAsync(tenantId, a, rep);
        var t0 = DateTime.UtcNow.AddHours(-71);

        var (_, first) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "dup@x.com", receivedAt: t0));
        var (_, second) = await IntakeAndProcessAsync(tenantId, Lead(a, email: " DUP@x.com ", receivedAt: DateTime.UtcNow));

        Assert.Equal(LeadProcessingOutcome.Created, first.Outcome);
        Assert.Equal(LeadProcessingOutcome.Duplicate, second.Outcome);
        Assert.NotEqual(first.LeadId, second.LeadId);

        var dup = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == second.LeadId));
        Assert.Equal((LeadStatus.Duplicate, first.LeadId, (Guid?)null), (dup.Status, dup.DuplicateOfLeadId, dup.AssignedUserId));
        var original = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == first.LeadId));
        Assert.Equal(dup.CustomerId, original.CustomerId);

        // A note on the original says another inquiry came in, without repeating anything the customer wrote.
        var note = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(x => x.LeadId == first.LeadId));
        Assert.Equal(ActivityKind.Note, note.Kind);
        Assert.Contains(second.LeadId.ToString(), note.Body);

        // Routed once, one SLA job, no opportunity for the duplicate; the duplicate is announced as created (FormSubmission link).
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadUnassigned));
        Assert.Empty(await JobDueTimesAsync(tenantId, second.LeadId));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Opportunity>().CountAsync()));
        Assert.Equal(2, (await OutboxAsync(tenantId, CrmEvents.LeadCreated)).Count);

        // Another rooftop or another lead type is not a duplicate.
        var (_, otherRooftop) = await IntakeAndProcessAsync(tenantId, Lead(b, email: "dup@x.com"));
        var (_, otherType) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "dup@x.com", type: LeadType.Service));
        Assert.Equal(LeadProcessingOutcome.Created, otherRooftop.Outcome);
        Assert.Equal(LeadProcessingOutcome.Created, otherType.Outcome);

        // A lead no longer open (worked to Lost) does not absorb a new inquiry.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var l = await db.Set<Lead>().SingleAsync(x => x.Id == first.LeadId);
            l.Status = LeadStatus.Lost;
            await db.SaveChangesAsync();
        }

        var (_, afterLost) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "dup@x.com"));
        Assert.Equal(LeadProcessingOutcome.Created, afterLost.Outcome);
    }

    [Fact]
    public async Task Inquiry_after_72h_is_new_lead()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var (_, first) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "late@x.com", receivedAt: DateTime.UtcNow.AddHours(-73)));
        var (_, second) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "late@x.com"));

        Assert.Equal(LeadProcessingOutcome.Created, first.Outcome);
        Assert.Equal(LeadProcessingOutcome.Created, second.Outcome);
        var leads = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().ToListAsync());
        Assert.Equal(2, leads.Count);
        Assert.All(leads, l => Assert.Null(l.DuplicateOfLeadId));
        Assert.Single(leads.Select(l => l.CustomerId).Distinct());
    }

    [Fact]
    public async Task Reprocessing_same_raw_is_noop()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var (accepted, first) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "again@x.com"));

        ProcessResult second;
        await using (var db = TenantScope.Create(Sql, tenantId))
            second = await Processor().ProcessAsync(db, accepted.Lead!, Ct);

        Assert.Equal(new ProcessResult(first.LeadId, LeadProcessingOutcome.AlreadyProcessed), second);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadUnassigned));
    }

    [Fact]
    public async Task Sales_lead_creates_opportunity()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        await RuleAsync(tenantId, a, rep);

        var (_, sales) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "buyer@x.com"));
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == sales.LeadId));
        var opportunity = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync());
        Assert.Equal((sales.LeadId, lead.CustomerId, a, OpportunityStage.New, (Guid?)rep, (DateTime?)null),
            (opportunity.LeadId!.Value, opportunity.CustomerId, opportunity.RooftopId, opportunity.Stage, opportunity.SalespersonId, opportunity.ClosedAt));

        // A service lead gets none.
        await IntakeAndProcessAsync(tenantId, Lead(a, email: "fixit@x.com", type: LeadType.Service));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Opportunity>().CountAsync()));
    }

    [Fact]
    public async Task Unassigned_lead_emits_unassigned_event()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var receivedAt = DateTime.UtcNow.AddMinutes(-2);

        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "nobody-home@x.com", receivedAt: receivedAt));

        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == result.LeadId));
        Assert.Null(lead.AssignedUserId);
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));
        var unassigned = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadUnassigned));
        Assert.Equal(["leadId", "rooftopId"], PropertyNames(unassigned.Payload));
        Assert.Equal((result.LeadId, a), (GuidOf(unassigned.Payload, "leadId")!.Value, GuidOf(unassigned.Payload, "rooftopId")!.Value));

        var keys = (await OutboxAsync(tenantId)).Select(m => m.RoutingKey).Where(k => k != CrmEvents.LeadReceived).Order(StringComparer.Ordinal).ToList();
        Assert.Equal([CrmEvents.LeadCreated, CrmEvents.LeadUnassigned], keys);

        // ReceivedAt is the provider's request date; the SLA job is due ReceivedAt + 15 min by default.
        Assert.True(Math.Abs((lead.ReceivedAt - receivedAt).TotalMilliseconds) < 5);
        var due = Assert.Single(await JobDueTimesAsync(tenantId, result.LeadId));
        Assert.True(Math.Abs((due - receivedAt.AddMinutes(LeadProcessor.DefaultSlaMinutes)).TotalMilliseconds) < 5);
    }

    [Fact]
    public async Task Assigned_lead_emits_assigned_event_and_uses_rooftop_sla_setting()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        var bdc = await UserAsync(tenantId, a);
        await RuleAsync(tenantId, a, rep, bdc);
        var settings = new FakeSettings(
            new() { [LeadProcessor.SlaSettingKey] = "60" }, new() { [a] = new() { [LeadProcessor.SlaSettingKey] = "30" } });
        var future = DateTime.UtcNow.AddDays(2);

        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "assigned@x.com", receivedAt: future), Processor(settings));

        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == result.LeadId));
        Assert.Equal((rep, bdc), (lead.AssignedUserId!.Value, lead.BdcUserId!.Value));
        var assigned = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));
        Assert.Equal(["actorUserId", "assignedUserId", "bdcUserId", "customerId", "leadId", "rooftopId"], PropertyNames(assigned.Payload));
        // Routing assigned it, not a person: no one caused it, so the assignee is told as news.
        Assert.Equal(JsonValueKind.Null, assigned.Payload.GetProperty("actorUserId").ValueKind);
        Assert.Equal((result.LeadId, lead.CustomerId, a, rep, bdc),
            (GuidOf(assigned.Payload, "leadId")!.Value, GuidOf(assigned.Payload, "customerId")!.Value, GuidOf(assigned.Payload, "rooftopId")!.Value,
             GuidOf(assigned.Payload, "assignedUserId")!.Value, GuidOf(assigned.Payload, "bdcUserId")!.Value));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadUnassigned));

        // A request date in the future is not believed: ReceivedAt is never later than intake. The rooftop's 30 min beats the tenant's 60.
        Assert.True(lead.ReceivedAt <= DateTime.UtcNow);
        var due = Assert.Single(await JobDueTimesAsync(tenantId, result.LeadId));
        Assert.True(Math.Abs((due - lead.ReceivedAt.AddMinutes(30)).TotalMilliseconds) < 5);
    }

    [Fact]
    public async Task Sla_breach_event_when_no_response()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        await RuleAsync(tenantId, a, rep);
        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "slow@x.com"));

        await RunSlaJobAsync(tenantId, result.LeadId);

        var breached = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadSlaBreached));
        Assert.Equal(["assignedUserId", "leadId", "rooftopId"], PropertyNames(breached.Payload));
        Assert.Equal((result.LeadId, a, rep),
            (GuidOf(breached.Payload, "leadId")!.Value, GuidOf(breached.Payload, "rooftopId")!.Value, GuidOf(breached.Payload, "assignedUserId")!.Value));
        Assert.Equal(a, breached.RooftopId);

        // Idempotent: a second run of the same job (lease expired after its commit) announces nothing more.
        await RunSlaJobAsync(tenantId, result.LeadId);
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadSlaBreached));

        // A job for a lead that does not exist (or is gone) does nothing.
        await RunSlaJobAsync(tenantId, Guid.NewGuid());
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadSlaBreached));
    }

    [Fact]
    public async Task No_breach_when_responded()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "quick@x.com"));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var lead = await db.Set<Lead>().SingleAsync(l => l.Id == result.LeadId);
            lead.FirstResponseAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        await RunSlaJobAsync(tenantId, result.LeadId);

        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadSlaBreached));
    }

    /// <summary>Runs the SLA handler as SchedulerHost does: one transaction, save, commit.</summary>
    private async Task RunSlaJobAsync(Guid tenantId, Guid leadId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await new LeadSlaJobHandler(TimeProvider.System).HandleAsync(
            new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.FirstResponseDueJob, leadId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Failure_mid_processing_rolls_back_everything()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        var rule = await RuleAsync(tenantId, a, rep);
        var accepted = await AcceptAsync(tenantId, Lead(a, email: "boom@x.com",
            consent: new LeadConsent(ContactChannel.Email, "boom@x.com", "Email me", DateTime.UtcNow), comments: "hi"));

        var processor = Processor();
        var steps = new List<string>();
        processor.Checkpoint = (step, _, _) =>
        {
            steps.Add(step);
            return step == "before-events" ? throw new InvalidOperationException("boom") : Task.CompletedTask;
        };

        await using (var db = TenantScope.Create(Sql, tenantId))
            await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(db, accepted.Lead!, Ct));
        Assert.Contains("before-events", steps);

        // Customer, contact points, consent, source, lead, opportunity, activity, cursor, SLA job, status and events: all gone.
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<CustomerEmail>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<ContactConsent>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<LeadSource>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Opportunity>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Activity>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<LeadRoutingCursor>().CountAsync(c => c.RuleId == rule)));
        Assert.Equal(0, (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k", ("@t", tenantId), ("@k", CrmEvents.FirstResponseDueJob)))!);
        Assert.Equal(LeadRawPayloadStatus.Received,
            await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Select(r => r.ProcessingStatus).SingleAsync()));
        Assert.Equal([CrmEvents.LeadReceived], (await OutboxAsync(tenantId)).Select(m => m.RoutingKey));

        // And it can be processed afterwards, from scratch.
        processor.Checkpoint = null;
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(LeadProcessingOutcome.Created, (await processor.ProcessAsync(db, accepted.Lead!, Ct)).Outcome);
        Assert.Equal(rep, await ReadAsync(tenantId, db => db.Set<Lead>().Select(l => l.AssignedUserId).SingleAsync()));
    }

    // ---------------------------------------------------------------- fix round 1 (R23, R24, R25)

    [Fact]
    public async Task Out_of_order_processing_still_links_duplicate()
    {
        // R23: the later inquiry is processed first (a redelivery after 1205, or a backdated requestdate); the earlier one must still
        // be linked, not become a second open lead.
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var later = await AcceptAsync(tenantId, Lead(a, email: "order@x.com", receivedAt: DateTime.UtcNow.AddMinutes(-5)));
        var earlier = await AcceptAsync(tenantId, Lead(a, email: "order@x.com", receivedAt: DateTime.UtcNow.AddHours(-10)));

        ProcessResult first, second;
        await using (var db = TenantScope.Create(Sql, tenantId))
            first = await Processor().ProcessAsync(db, later.Lead!, Ct);
        await using (var db = TenantScope.Create(Sql, tenantId))
            second = await Processor().ProcessAsync(db, earlier.Lead!, Ct);

        Assert.Equal(LeadProcessingOutcome.Created, first.Outcome);
        Assert.Equal(LeadProcessingOutcome.Duplicate, second.Outcome);
        var dup = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == second.LeadId));
        Assert.Equal((LeadStatus.Duplicate, (Guid?)first.LeadId), (dup.Status, dup.DuplicateOfLeadId));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync(l => l.Status == LeadStatus.New)));

        // Still bounded: more than 72 h apart either way is a new lead.
        var (_, far) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "order@x.com", receivedAt: DateTime.UtcNow.AddHours(-90)));
        Assert.Equal(LeadProcessingOutcome.Created, far.Outcome);
    }

    [Fact]
    public async Task Corrected_resend_after_rejection_is_processed()
    {
        // R24a: a rejected payload dedupes on its bytes, never on the provider id, so the provider's corrected resend with the same id
        // is stored and processed.
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rejected = await AcceptAsync(tenantId, lead: null, Encoding.UTF8.GetBytes("<adf><broken"), providerLeadId: "vendor:77",
            rejectReason: "xml", rooftopId: a);
        var corrected = await AcceptAsync(tenantId, Lead(a, email: "fixed@x.com"), providerLeadId: "vendor:77");

        Assert.Equal(LeadRawPayloadStatus.Rejected, rejected.Status);
        Assert.False(corrected.AlreadyReceived);
        Assert.NotEqual(rejected.RawPayloadId, corrected.RawPayloadId);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(LeadProcessingOutcome.Created, (await Processor().ProcessAsync(db, corrected.Lead!, Ct)).Outcome);

        // The id still dedupes parsed resends.
        Assert.True((await AcceptAsync(tenantId, Lead(a, email: "fixed@x.com"), providerLeadId: "vendor:77")).AlreadyReceived);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " | " + exception)));
        }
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

    private async Task<List<DateTime>> ReconcileDueTimesAsync(Guid tenantId, Guid rawId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", tenantId), ("@k", CrmEvents.ReconcileJob), ("@r", rawId)))
        .Select(r => (DateTime)r[0]!).ToList();

    [Fact]
    public async Task Stuck_received_lead_is_reenqueued_by_reconcile_job()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var before = DateTime.UtcNow;
        var accepted = await AcceptAsync(tenantId, Lead(a, email: "stuck.person@x.com", first: "Stuck", last: "Person"));

        // Intake scheduled the reconcile job +15 min, in its transaction.
        var due = Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId));
        Assert.InRange(due, before.AddMinutes(15).AddSeconds(-1), DateTime.UtcNow.AddMinutes(15).AddSeconds(1));

        var logger = new ListLogger<LeadReconcileJobHandler>();
        for (var i = 1; i <= LeadReconcileJobHandler.MaxReenqueues; i++)
        {
            var started = DateTime.UtcNow;
            await RunReconcileAsync(tenantId, accepted.RawPayloadId, logger);
            var received = await OutboxAsync(tenantId, CrmEvents.LeadReceived);
            Assert.Equal(1 + i, received.Count);
            Assert.All(received, m => Assert.Equal(accepted.RawPayloadId, GuidOf(m.Payload, "rawPayloadId")));
            Assert.Equal(a, received[^1].RooftopId);
            // Rescheduled itself 15 min on.
            Assert.True(Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId)) >= started.AddMinutes(15).AddSeconds(-1));
            Assert.Equal(i, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Select(r => r.ReconcileAttempts).SingleAsync()));
        }

        Assert.Equal(LeadReconcileJobHandler.MaxReenqueues, logger.Entries.Count(e => e.Level == LogLevel.Error));

        // The 4th run gives up: Critical, no more events, no reschedule.
        var lastDue = Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId));
        await RunReconcileAsync(tenantId, accepted.RawPayloadId, logger);
        Assert.Equal(1 + LeadReconcileJobHandler.MaxReenqueues, (await OutboxAsync(tenantId, CrmEvents.LeadReceived)).Count);
        Assert.Equal(lastDue, Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId)));
        var critical = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains(accepted.RawPayloadId.ToString(), critical.Message);
        // Ids only.
        Assert.All(logger.Entries, e => Assert.DoesNotContain("stuck.person@x.com", e.Message, StringComparison.OrdinalIgnoreCase));
        Assert.All(logger.Entries, e => Assert.DoesNotContain("Person", e.Message, StringComparison.Ordinal));

        // The re-enqueued event is processable.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var envelope = (await OutboxAsync(tenantId, CrmEvents.LeadReceived))[^1];
            var lead = envelope.Payload.Deserialize<LeadReceived>(IntegrationEvent.JsonOptions)!;
            Assert.Equal(LeadProcessingOutcome.Created, (await Processor().ProcessAsync(db, lead, Ct)).Outcome);
        }
    }

    [Fact]
    public async Task Reconcile_is_noop_for_processed_lead()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var (accepted, _) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "done@x.com"));
        var due = Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId));
        var logger = new ListLogger<LeadReconcileJobHandler>();

        await RunReconcileAsync(tenantId, accepted.RawPayloadId, logger);
        await RunReconcileAsync(tenantId, accepted.RawPayloadId, logger);

        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Equal(due, Assert.Single(await ReconcileDueTimesAsync(tenantId, accepted.RawPayloadId)));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Select(r => r.ReconcileAttempts).SingleAsync()));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);

        // Rejected payloads schedule no reconcile at all; a job for a missing raw does nothing.
        var rejected = await AcceptAsync(tenantId, lead: null, [9, 9, 9], rejectReason: "xml", rooftopId: a);
        Assert.Empty(await ReconcileDueTimesAsync(tenantId, rejected.RawPayloadId));
        await RunReconcileAsync(tenantId, rejected.RawPayloadId, logger);
        await RunReconcileAsync(tenantId, Guid.NewGuid(), logger);
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }

    [Fact]
    public async Task Concurrent_sla_runs_emit_one_breach()
    {
        // R25: two runs of the same job at once (possible after a lease expiry) serialise on the lead row.
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var (_, result) = await IntakeAndProcessAsync(tenantId, Lead(a, email: "race@x.com"));
        var job = new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.FirstResponseDueJob, result.LeadId, 1, Guid.NewGuid());

        await using var db1 = TenantScope.Create(Sql, tenantId);
        await using var tx1 = await db1.Database.BeginTransactionAsync();
        await new LeadSlaJobHandler(TimeProvider.System).HandleAsync(job, db1, Ct);
        await db1.SaveChangesAsync();

        var second = Task.Run(async () =>
        {
            await using var db2 = TenantScope.Create(Sql, tenantId);
            await using var tx2 = await db2.Database.BeginTransactionAsync();
            await new LeadSlaJobHandler(TimeProvider.System).HandleAsync(job, db2, Ct);
            await db2.SaveChangesAsync();
            await tx2.CommitAsync();
        });
        await Task.Delay(500);
        Assert.False(second.IsCompleted, "the second run must wait for the first one's lead lock");
        await tx1.CommitAsync();
        await second;

        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadSlaBreached));
    }

    // ---------------------------------------------------------------- transactions, deadlocks, consumer path

    [Fact]
    public async Task Deadlock_victim_is_retried_in_a_fresh_transaction()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var bystander = await CrmTestData.CustomerAsync(Sql, tenantId, "By", "Stander");
        var accepted = await AcceptAsync(tenantId, Lead(a, email: "victim@x.com"));

        var processor = Processor();
        var attempts = 0;
        Task? other = null;
        processor.Checkpoint = async (step, db, ct) =>
        {
            if (step != "after-route" || ++attempts > 1)
                return;
            // A second session takes the bystander row, then waits for the raw payload row this transaction holds (UPDLOCK); this
            // transaction then asks for the bystander row: a deadlock, and the second session (DEADLOCK_PRIORITY HIGH) wins it.
            var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
            // BEGIN TRAN in its own unparameterised batch: inside sp_executesql it would trip the transaction-count check.
            await Db.ExecAsync(conn, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRAN;");
            await Db.ExecAsync(conn, "UPDATE crm.Customer SET FirstName = N'B2' WHERE Id = @id", ("@id", bystander));
            other = Task.Run(async () =>
            {
                await Db.ScalarAsync(conn, "SELECT ProcessingStatus FROM crm.LeadRawPayload WITH (UPDLOCK) WHERE Id = @id", ("@id", accepted.RawPayloadId));
                await Db.ExecAsync(conn, "ROLLBACK");
                await conn.DisposeAsync();
            }, CancellationToken.None);
            await Task.Delay(500, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE crm.Customer SET FirstName = N'B1' WHERE Id = {bystander}", ct);
        };

        ProcessResult result;
        await using (var db = TenantScope.Create(Sql, tenantId))
            result = await processor.ProcessAsync(db, accepted.Lead!, Ct);
        await other!;

        Assert.Equal(2, attempts);
        Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Equal(2, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
        Assert.Single(await JobDueTimesAsync(tenantId, result.LeadId));
    }

    [Fact]
    public async Task Deadlock_retries_are_bounded()
    {
        var sw = Stopwatch.StartNew();
        var calls = 0;
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        await using var db = TenantScope.Create(Sql, tenantId);
        var deadlock = await CaptureDeadlockAsync(tenantId);

        var thrown = await Assert.ThrowsAsync<SqlException>(() =>
            LeadTransaction.RunAsync<int>(db, _ => { calls++; throw deadlock; }, Ct));

        Assert.Equal(1205, thrown.Number);
        Assert.Equal(1 + LeadTransaction.MaxDeadlockRetries, calls);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));

        // With an ambient transaction the caller owns retrying: one attempt, the deadlock propagates (the consumer host treats it
        // as transient and redelivers).
        calls = 0;
        await using var tx = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<SqlException>(() => LeadTransaction.RunAsync<int>(db, _ => { calls++; throw deadlock; }, Ct));
        Assert.Equal(1, calls);
    }

    /// <summary>A real SqlException 1205 (they cannot be constructed): two sessions deadlocking on two tenant rows.</summary>
    private async Task<SqlException> CaptureDeadlockAsync(Guid tenantId)
    {
        var x = await CrmTestData.CustomerAsync(Sql, tenantId, "X", "X");
        var y = await CrmTestData.CustomerAsync(Sql, tenantId, "Y", "Y");
        await using var c1 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await using var c2 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await Db.ExecAsync(c1, "SET DEADLOCK_PRIORITY LOW; BEGIN TRAN;");
        await Db.ExecAsync(c1, "UPDATE crm.Customer SET FirstName = N'1' WHERE Id = @id", ("@id", x));
        await Db.ExecAsync(c2, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRAN;");
        await Db.ExecAsync(c2, "UPDATE crm.Customer SET FirstName = N'2' WHERE Id = @id", ("@id", y));
        var t2 = Task.Run(async () =>
        {
            await Db.ExecAsync(c2, "UPDATE crm.Customer SET FirstName = N'2' WHERE Id = @id", ("@id", x));
            await Db.ExecAsync(c2, "ROLLBACK");
        });
        await Task.Delay(300);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(c1, "UPDATE crm.Customer SET FirstName = N'1' WHERE Id = @id", ("@id", y)));
        await t2;
        Assert.Equal(1205, e.Number);
        return e;
    }

    [Fact]
    public async Task Received_handler_processes_inside_the_consumer_transaction()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var accepted = await AcceptAsync(tenantId, Lead(a, email: "handler@x.com"));
        var envelope = await ReceivedEnvelopeAsync(tenantId);
        var handler = CrmTestData.LeadReceivedHandler(Processor(), new FakeSettings());
        Assert.Equal("crm-leads", handler.Name);
        Assert.Equal(["crm:crm.lead.received"], handler.Bindings);

        // As ConsumerHost runs it: the host's transaction, handler, save, commit.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await handler.HandleAsync(envelope, db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(accepted.RawPayloadId, lead.RawPayloadId);
    }

    private async Task<IntegrationEvent> ReceivedEnvelopeAsync(Guid tenantId)
    {
        var row = await ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.RoutingKey == CrmEvents.LeadReceived));
        return new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId, row.OccurredAt,
            JsonDocument.Parse(row.PayloadJson).RootElement.Clone());
    }

    [Fact]
    public async Task Lead_received_event_is_processed_through_consumer_host()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var rep = await UserAsync(tenantId, a);
        await RuleAsync(tenantId, a, rep);
        var accepted = await AcceptAsync(tenantId, Lead(a, email: "through-the-broker@x.com"));
        var envelope = await ReceivedEnvelopeAsync(tenantId);

        await using var connection = new RabbitMqConnection(new RabbitMqOptions { Uri = platform.Rabbit.AmqpUri, ClientName = "crm-leads-test" });
        await using (var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await Topology.DeclareAsync(ch, Ct);

        var services = new ServiceCollection();
        services.AddScoped<MessageTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(Sql.AppConnectionString));
        await using var provider = services.BuildServiceProvider();
        var handler = CrmTestData.LeadReceivedHandler(Processor(), new FakeSettings());
        using var host = new ConsumerHost(connection, provider.GetRequiredService<IServiceScopeFactory>(), [handler],
            new ConsumerOptions { RetryDelays = [TimeSpan.FromMilliseconds(100)] }, NullLogger<ConsumerHost>.Instance, TimeProvider.System);
        await host.StartAsync(Ct);
        try
        {
            await WaitForConsumerAsync(connection, ConsumerHost.QueueName(handler));
            await using var publisher = new EventPublisher(connection);
            await publisher.PublishAsync(envelope, Ct);
            // The relay's redelivery of the same message: absorbed by the inbox.
            await publisher.PublishAsync(envelope, Ct);

            var sw = Stopwatch.StartNew();
            while (await ReadAsync(tenantId, db => db.Set<OutboxMessage>().CountAsync(m => m.RoutingKey == CrmEvents.LeadAssigned)) == 0)
            {
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "the lead was never processed");
                await Task.Delay(100);
            }

            await Task.Delay(500);
        }
        finally
        {
            await host.StopAsync(Ct);
        }

        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal((accepted.RawPayloadId, (Guid?)rep), (lead.RawPayloadId, lead.AssignedUserId));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
        await using var inbox = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        Assert.Equal(1, (int)(await Db.ScalarAsync(inbox,
            "SELECT COUNT(*) FROM platform.InboxMessage WHERE MessageId = @m AND Consumer = N'crm-leads'", ("@m", envelope.MessageId)))!);
    }

    private static async Task WaitForConsumerAsync(RabbitMqConnection connection, string queue)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
                if ((await ch.QueueDeclarePassiveAsync(queue, Ct)).ConsumerCount > 0) return;
            }
            catch (Exception ex) when (ex is RabbitMQ.Client.Exceptions.OperationInterruptedException or RabbitMQ.Client.Exceptions.AlreadyClosedException) { }
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"{queue} never got a consumer");
            await Task.Delay(50);
        }
    }
}
