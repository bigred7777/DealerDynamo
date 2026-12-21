using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// CRM daily work Task 6A (design 6.11, the owner's decision of 19 Dec 2026): a lead a person enters by hand (<c>POST /api/leads</c>) that
/// routing assigns to nobody goes to that person, when they are active and hold <c>lead.write</c> at the lead's store. Routed leads,
/// duplicates and leads from every other source are untouched. Made-up people, example.com addresses, 555 numbers.
/// </summary>
[Collection("platform")]
public sealed class ManualLeadOwnerTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] Write = ["lead.read", "lead.write"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- entered by hand

    [Fact]
    public async Task A_hand_entered_lead_nobody_is_routed_to_goes_to_the_person_who_entered_it()
    {
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "Owner");
        var jordan = await SignInAsync(t, "Jordan Sample", a);
        var processId = await SalesProcessAsync(t);

        // No routing rule at the store.
        var created = await CreateAsync(jordan, a, "Sales", "pat.sample@example.com");
        Assert.Equal(["leadId", "outcome"], created.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Created", created.GetProperty("outcome").GetString());
        var leadId = created.GetProperty("leadId").GetGuid();

        var lead = await ReadAsync(t, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == leadId));
        Assert.Equal(jordan.UserId, lead.AssignedUserId);
        Assert.Null(lead.BdcUserId);
        var opportunity = await ReadAsync(t, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.LeadId == leadId));
        Assert.Equal(jordan.UserId, opportunity.SalespersonId);

        // The same as a lead routed to them: created and assigned (no unassigned), the sales process's task is theirs, the lead reads so.
        await AssertAssignedEventsAsync(t, leadId, jordan.UserId, actor: jordan.UserId);
        var task = await ReadAsync(t, db => db.Set<CrmTask>().AsNoTracking().SingleAsync(x => x.LeadId == leadId));
        Assert.Equal(jordan.UserId, task.AssignedUserId);
        Assert.True(await ReadAsync(t, db => db.Set<ProcessEnrollment>().AnyAsync(e => e.LeadId == leadId && e.SalesProcessId == processId)));
        var detail = await JsonAsync(await jordan.Client.GetAsync($"/api/leads/{leadId}"), HttpStatusCode.OK);
        Assert.Equal(jordan.UserId, detail.GetProperty("assignedUserId").GetGuid());

        // A rule matches but its only member is disabled: routing still assigns nobody, so the lead is Jordan's too.
        var disabled = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Disabled);
        await CrmTestData.GrantAsync(Sql, t, disabled, Write, a);
        await RuleAsync(t, a, disabled);
        var second = (await CreateAsync(jordan, a, "Sales", "alex.sample@example.com")).GetProperty("leadId").GetGuid();
        Assert.Equal(jordan.UserId, await ReadAsync(t, db => db.Set<Lead>().Where(l => l.Id == second).Select(l => l.AssignedUserId).SingleAsync()));
        Assert.Equal(jordan.UserId, await ReadAsync(t, db => db.Set<Opportunity>().Where(o => o.LeadId == second).Select(o => o.SalespersonId).SingleAsync()));
        await AssertAssignedEventsAsync(t, second, jordan.UserId, actor: jordan.UserId);
    }

    [Fact]
    public async Task A_hand_entered_service_lead_nobody_is_routed_to_goes_to_the_person_who_entered_it()
    {
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "OwnerSvc");
        var jordan = await SignInAsync(t, "Jordan Sample", a);

        var leadId = (await CreateAsync(jordan, a, "Service", "sam.sample@example.com")).GetProperty("leadId").GetGuid();

        Assert.Equal(jordan.UserId, await ReadAsync(t, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.AssignedUserId).SingleAsync()));
        Assert.False(await ReadAsync(t, db => db.Set<Opportunity>().AnyAsync(o => o.LeadId == leadId)));
        await AssertAssignedEventsAsync(t, leadId, jordan.UserId, actor: jordan.UserId);
    }

    [Fact]
    public async Task A_hand_entered_lead_that_routing_assigns_keeps_the_routed_person()
    {
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "OwnerRouted");
        var jordan = await SignInAsync(t, "Jordan Sample", a);
        var riley = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Riley Example", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, riley, Write, a);
        await RuleAsync(t, a, riley);

        var leadId = (await CreateAsync(jordan, a, "Sales", "drew.sample@example.com")).GetProperty("leadId").GetGuid();

        Assert.Equal(riley, await ReadAsync(t, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.AssignedUserId).SingleAsync()));
        Assert.Equal(riley, await ReadAsync(t, db => db.Set<Opportunity>().Where(o => o.LeadId == leadId).Select(o => o.SalespersonId).SingleAsync()));
        // Routed to Riley, but Jordan entered it: the event names Jordan as the one who caused it, so only Riley is told as news.
        await AssertAssignedEventsAsync(t, leadId, riley, actor: jordan.UserId);
    }

    [Fact]
    public async Task A_hand_entered_lead_stays_unassigned_when_the_person_cannot_hold_leads_at_that_store()
    {
        // Not reachable through POST /api/leads (it needs lead.write at the store, and sign-in an active person), so the service is called
        // as the person: lead.write at the other store only, an inactive person with lead.write here, lead.read only here.
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, "OwnerNot");
        var elsewhere = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Taylor Sample", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, elsewhere, Write, b);
        var inactive = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Quinn Example", UserStatus.Disabled);
        await CrmTestData.GrantAsync(Sql, t, inactive, Write, a);
        var reader = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Morgan Example", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, reader, ["lead.read"], a);

        foreach (var (person, email) in new[] { (elsewhere, "one@example.com"), (inactive, "two@example.com"), (reader, "three@example.com") })
        {
            ManualLeadResult result;
            await using (var db = TenantScope.Create(Sql, t, person))
                result = await Service(db).CreateManualAsync(Manual(a, email), Ct);

            Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
            Assert.Null(await ReadAsync(t, db => db.Set<Lead>().Where(l => l.Id == result.LeadId).Select(l => l.AssignedUserId).SingleAsync()));
            Assert.Null(await ReadAsync(t, db => db.Set<Opportunity>().Where(o => o.LeadId == result.LeadId).Select(o => o.SalespersonId).SingleAsync()));
            await AssertUnassignedEventsAsync(t, result.LeadId);
        }
    }

    // ---------------------------------------------------------------- every other source

    [Fact]
    public async Task A_lead_from_another_source_that_routing_assigns_to_nobody_stays_unassigned()
    {
        // Every call below runs as Jordan, who could hold the lead (active, lead.write at the store): only hand entry gives it to them.
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "OwnerOther");
        var jordan = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Jordan Sample", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, jordan, Write, a);
        var processor = _api.Services.GetRequiredService<LeadProcessor>();
        var leads = new List<Guid>();

        // ADF over HTTP, a web form and an inbound text from an unknown sender, processed as their paths do (no person passed).
        foreach (var (format, source, email) in new[] { ("adf", "adf-http", "adf@example.com"), ("form", "website", "form@example.com"), ("sms", "inbound-sms", "sms@example.com") })
        {
            await using var db = TenantScope.Create(Sql, t, jordan);
            var accepted = await AcceptAsync(db, a, format, source, email, IntakeOptions.Manual);
            leads.Add((await processor.ProcessAsync(db, accepted.Lead!, Ct)).LeadId);
        }

        // A person passed with a payload that was not entered by hand: the payload's format decides.
        await using (var db = TenantScope.Create(Sql, t, jordan))
        {
            var accepted = await AcceptAsync(db, a, "adf", "adf-http", "claimed@example.com", IntakeOptions.Manual);
            leads.Add((await processor.ProcessAsync(db, accepted.Lead!, jordan, Ct)).LeadId);
        }

        // Public ADF intake, then the crm.lead.received consumer in the host's transaction.
        await using (var db = TenantScope.Create(Sql, t, jordan))
            await AcceptAsync(db, a, "adf", "adf-http", "consumer@example.com", IntakeOptions.Provider);
        var envelope = await ReceivedEnvelopeAsync(t);
        var handler = CrmTestData.LeadReceivedHandler(processor, _api.Services.GetRequiredService<ITenantSettingsCache>());
        await using (var db = TenantScope.Create(Sql, t, jordan))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await handler.HandleAsync(envelope, db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var all = await ReadAsync(t, db => db.Set<Lead>().AsNoTracking().Select(l => new { l.Id, l.AssignedUserId, l.Status }).ToListAsync());
        Assert.Equal(5, all.Count);
        Assert.Superset(leads.ToHashSet(), all.Select(l => l.Id).ToHashSet());
        Assert.All(all, l => Assert.Equal((LeadStatus.New, (Guid?)null), (l.Status, l.AssignedUserId)));
        Assert.Empty(await ReadAsync(t, db => db.Set<Opportunity>().Where(o => o.SalespersonId != null).ToListAsync()));
        foreach (var lead in all)
            await AssertUnassignedEventsAsync(t, lead.Id);
    }

    [Fact]
    public async Task A_hand_entered_duplicate_is_not_assigned_by_this_rule()
    {
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "OwnerDup");
        var jordan = await SignInAsync(t, "Jordan Sample", a);
        var processor = _api.Services.GetRequiredService<LeadProcessor>();
        Guid original;
        await using (var db = TenantScope.Create(Sql, t))
            original = (await processor.ProcessAsync(db, (await AcceptAsync(db, a, "adf", "adf-http", "robin.sample@example.com", IntakeOptions.Manual)).Lead!, Ct)).LeadId;

        // The same customer entered by hand within 72 hours: a linked duplicate, not routed and not given to Jordan.
        var created = await CreateAsync(jordan, a, "Sales", "robin.sample@example.com");
        Assert.Equal("Duplicate", created.GetProperty("outcome").GetString());
        var duplicate = created.GetProperty("leadId").GetGuid();

        var rows = await ReadAsync(t, db => db.Set<Lead>().AsNoTracking().ToDictionaryAsync(l => l.Id));
        Assert.Equal((LeadStatus.Duplicate, original, (Guid?)null), (rows[duplicate].Status, rows[duplicate].DuplicateOfLeadId, rows[duplicate].AssignedUserId));
        Assert.Null(rows[original].AssignedUserId);
        Assert.Empty(await EventsAsync(t, CrmEvents.LeadAssigned));
        Assert.Equal([CrmEvents.LeadCreated], (await LeadEventsAsync(t, duplicate)).Select(e => e.RoutingKey));
    }

    // ---------------------------------------------------------------- helpers

    private async Task<SignedInUser> SignInAsync(Guid tenantId, string name, Guid store)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: name);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Write, store);
        return user;
    }

    private static async Task<JsonElement> CreateAsync(SignedInUser user, Guid store, string type, string email) =>
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/leads", new
        {
            rooftopId = store, sourceName = "Phone-up", category = "Phone", type,
            person = new { firstName = "Pat", lastName = "Sample", email, phone = (string?)null },
        }), HttpStatusCode.Created);

    private static LeadReceived Manual(Guid store, string email) =>
        new(LeadReceived.CurrentVersion, Guid.Empty, store, "Phone-up", LeadSourceCategory.Phone, LeadType.Sales, null,
            new LeadPerson("Pat", "Sample", email, null, null), null, null, null, null, null);

    private LeadService Service(PlatformDbContext db) =>
        new(db, new SqlJobScheduler(db), new LeadIntake(TimeProvider.System), _api.Services.GetRequiredService<LeadProcessor>(),
            _api.Services.GetRequiredService<EnrollmentService>(), TimeProvider.System);

    /// <summary>Stores a raw payload of <paramref name="format"/> for a new person at <paramref name="store"/>, committed.</summary>
    private static async Task<IntakeResult> AcceptAsync(PlatformDbContext db, Guid store, string format, string source, string email, IntakeOptions options)
    {
        var lead = new LeadReceived(LeadReceived.CurrentVersion, Guid.Empty, store, "Website", LeadSourceCategory.Internet, LeadType.Sales, null,
            new LeadPerson("Pat", "Sample", email, null, null), null, null, null, null, null);
        var raw = Encoding.UTF8.GetBytes($"<adf><prospect><id>{Guid.NewGuid()}</id></prospect></adf>");
        return await new LeadIntake(TimeProvider.System).AcceptAsync(db, new IntakeInput(store, format, source, raw, lead, null, null), options, Ct);
    }

    /// <summary>A sales process for every source with one Call step, so enrollment makes a task for the lead's assignee.</summary>
    private async Task<Guid> SalesProcessAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var process = new SalesProcess { TenantId = tenantId, Name = "Follow up " + Guid.NewGuid().ToString("N")[..6] };
        db.Add(process);
        db.Add(new SalesProcessStep { TenantId = tenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Call, OffsetMinutes = 60 });
        await db.SaveChangesAsync();
        return process.Id;
    }

    /// <summary>A routing rule at <paramref name="store"/> whose team is <paramref name="member"/> alone.</summary>
    private async Task RuleAsync(Guid tenantId, Guid store, Guid member)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var team = new Team { TenantId = tenantId, Name = "Sales " + Guid.NewGuid().ToString("N")[..8], RooftopId = store };
        db.Add(team);
        db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = member });
        db.Add(new LeadRoutingRule { TenantId = tenantId, RooftopId = store, Priority = 1, TeamId = team.Id, IsActive = true });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The lead's events are created and assigned (to <paramref name="assignee"/>, no BDC), as for a lead routed at creation, and the
    /// assigned event names <paramref name="actor"/>, the person who entered the lead, as the one who caused it.
    /// </summary>
    private async Task AssertAssignedEventsAsync(Guid tenantId, Guid leadId, Guid assignee, Guid actor)
    {
        var events = await LeadEventsAsync(tenantId, leadId);
        Assert.Equal([CrmEvents.LeadAssigned, CrmEvents.LeadCreated], events.Select(e => e.RoutingKey).Order(StringComparer.Ordinal));
        var assigned = events.Single(e => e.RoutingKey == CrmEvents.LeadAssigned).Payload;
        Assert.Equal(assignee, assigned.GetProperty("assignedUserId").GetGuid());
        Assert.Equal(JsonValueKind.Null, assigned.GetProperty("bdcUserId").ValueKind);
        Assert.Equal(actor, assigned.GetProperty("actorUserId").GetGuid());
    }

    /// <summary>The lead's events are created and unassigned (no assigned), as for any lead routing gives nobody.</summary>
    private async Task AssertUnassignedEventsAsync(Guid tenantId, Guid leadId) =>
        Assert.Equal([CrmEvents.LeadCreated, CrmEvents.LeadUnassigned],
            (await LeadEventsAsync(tenantId, leadId)).Select(e => e.RoutingKey).Order(StringComparer.Ordinal));

    private sealed record Outbound(string RoutingKey, JsonElement Payload);

    private async Task<List<Outbound>> EventsAsync(Guid tenantId, string? routingKey = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await db.Set<OutboxMessage>().AsNoTracking().Where(m => routingKey == null || m.RoutingKey == routingKey)
                .Select(m => new { m.RoutingKey, m.PayloadJson }).ToListAsync())
            .Select(m => new Outbound(m.RoutingKey, JsonDocument.Parse(m.PayloadJson).RootElement.Clone())).ToList();
    }

    /// <summary>The lead events (<c>crm.lead.*</c> but received, which carries no lead id) whose payload names <paramref name="leadId"/>.</summary>
    private async Task<List<Outbound>> LeadEventsAsync(Guid tenantId, Guid leadId) =>
        [.. (await EventsAsync(tenantId)).Where(e => e.RoutingKey.StartsWith("crm.lead.", StringComparison.Ordinal)
            && e.Payload.TryGetProperty("leadId", out var id) && id.ValueKind == JsonValueKind.String && id.GetGuid() == leadId)];

    private async Task<IntegrationEvent> ReceivedEnvelopeAsync(Guid tenantId)
    {
        var row = await ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.RoutingKey == CrmEvents.LeadReceived));
        return new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId, row.OccurredAt,
            JsonDocument.Parse(row.PayloadJson).RootElement.Clone());
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
