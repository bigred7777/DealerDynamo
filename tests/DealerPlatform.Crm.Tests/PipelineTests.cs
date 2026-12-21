using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 9: the staff API for leads and opportunities (list/get, manual entry, assign, status, stage, reprocess).</summary>
[Collection("platform")]
public sealed class PipelineTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string Conflict = "https://dealer-platform/errors/conflict";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string SoldViaDealBooking = "https://dealer-platform/errors/sold-via-deal-booking";
    private const string InvalidTransition = "https://dealer-platform/errors/invalid-transition";
    private const string AdfRejected = "https://dealer-platform/errors/adf-rejected";
    private const string InvalidStage = "https://dealer-platform/errors/invalid-stage";

    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] Read = ["lead.read"];
    private static readonly string[] Write = ["lead.read", "lead.write"];
    private static readonly string[] WriteAssign = ["lead.read", "lead.write", "lead.assign"];
    private static readonly string[] LeadWriteOnly = ["lead.write"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private async Task<(SignedInUser User, Guid TenantId, Guid A, Guid B)> UserAtAAsync(string[] permissions)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Pipe");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, a);
        return (user, tenantId, a, b);
    }

    private async Task<Guid> RepAsync(Guid tenantId, string[] permissions, UserStatus status = UserStatus.Active, params Guid[] rooftops)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(await TestPeople.NewAsync(Sql, tenantId, $"u{Guid.NewGuid():N}@example.test", "Rep", status, id));
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, tenantId, id, permissions, rooftops);
        return id;
    }

    private async Task<(Guid LeadId, Guid CustomerId, Guid? OpportunityId)> SeedAsync(
        Guid tenantId, Guid rooftopId, LeadStatus status = LeadStatus.New, bool opportunity = false, OpportunityStage stage = OpportunityStage.New,
        Guid? salesperson = null)
    {
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Doe", [$"p{Guid.NewGuid():N}@x.example"]);
        await using var db = TenantScope.Create(Sql, tenantId);
        var source = new LeadSource { TenantId = tenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
        db.Add(source);
        var lead = new Lead
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = status,
            ReceivedAt = DateTime.UtcNow,
        };
        db.Add(lead);
        Opportunity? opp = null;
        if (opportunity)
        {
            opp = new Opportunity
            {
                TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, LeadId = lead.Id, Stage = stage, SalespersonId = salesperson,
                ClosedAt = stage == OpportunityStage.Lost ? DateTime.UtcNow : null, LostReason = stage == OpportunityStage.Lost ? "gone" : null,
            };
            db.Add(opp);
        }

        await db.SaveChangesAsync();
        return (lead.Id, customerId, opp?.Id);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task<string> ETagAsync(SignedInUser user, string uri)
    {
        var response = await user.Client.GetAsync(uri);
        await JsonAsync(response, HttpStatusCode.OK);
        return response.Headers.ETag!.Tag;
    }

    private static HttpRequestMessage Post(string uri, object? body, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body ?? new { }) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    /// <summary>GET the ETag, then POST with it.</summary>
    private static async Task<HttpResponseMessage> ActAsync(SignedInUser user, string resource, string action, object body)
    {
        var etag = await ETagAsync(user, resource);
        return await user.Client.SendAsync(Post($"{resource}/{action}", body, etag));
    }

    private sealed record Outbound(string RoutingKey, Guid? RooftopId, JsonElement Payload);

    private async Task<List<Outbound>> OutboxAsync(Guid tenantId, string routingKey)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == routingKey)
                .Select(m => new { m.RoutingKey, m.RooftopId, m.PayloadJson }).ToListAsync())
            .Select(m => new Outbound(m.RoutingKey, m.RooftopId, JsonDocument.Parse(m.PayloadJson).RootElement.Clone())).ToList();
    }

    private async Task<int> JobCountAsync(Guid tenantId, string kind, Guid refId) =>
        (int)(await Db.ScalarAsync(await Db.OpenAsync(Sql.AdminConnectionString, null),
            "SELECT COUNT(*) FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", tenantId), ("@k", kind), ("@r", refId)))!;

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    // ---------------------------------------------------------------- list / get

    [Fact]
    public async Task Lead_list_scoped_to_allowed_rooftops()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(Read);
        var (atA, _, _) = await SeedAsync(tenantId, a);
        var (atB, _, _) = await SeedAsync(tenantId, b);

        var page = await JsonAsync(await user.Client.GetAsync("/api/leads"), HttpStatusCode.OK);
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal(25, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(atA, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        await ProblemAsync(await user.Client.GetAsync($"/api/leads?rooftopId={b}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.GetAsync($"/api/leads/{atB}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.GetAsync("/api/leads?pageSize=101"), HttpStatusCode.BadRequest, ValidationFailed);

        var get = await user.Client.GetAsync($"/api/leads/{atA}");
        var lead = await JsonAsync(get, HttpStatusCode.OK);
        Assert.NotNull(get.Headers.ETag);
        Assert.Equal("New", lead.GetProperty("status").GetString());
        Assert.Equal(a, lead.GetProperty("rooftopId").GetGuid());

        // Filters: status and assignedTo=me.
        Assert.Equal(0, (await JsonAsync(await user.Client.GetAsync("/api/leads?status=Working"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await JsonAsync(await user.Client.GetAsync("/api/leads?assignedTo=me"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        await ProblemAsync(await user.Client.GetAsync("/api/leads?status=Nope"), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Opportunity_list_and_get_scoped_to_allowed_rooftops()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(Read);
        var (_, _, oppA) = await SeedAsync(tenantId, a, opportunity: true);
        var (_, _, oppB) = await SeedAsync(tenantId, b, opportunity: true);

        var page = await JsonAsync(await user.Client.GetAsync("/api/opportunities"), HttpStatusCode.OK);
        Assert.Equal(oppA, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        await ProblemAsync(await user.Client.GetAsync($"/api/opportunities/{oppB}"), HttpStatusCode.NotFound, NotFound);
        Assert.Equal("New", (await JsonAsync(await user.Client.GetAsync($"/api/opportunities/{oppA}"), HttpStatusCode.OK)).GetProperty("stage").GetString());
    }

    // ---------------------------------------------------------------- manual entry

    [Fact]
    public async Task Manual_lead_goes_through_processor()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(Write);
        var body = new
        {
            rooftopId = a, sourceName = "Phone-up", category = "Phone", type = "Sales",
            person = new { firstName = "Sam", lastName = "Caller", email = " Sam@X.example ", phone = "(555) 010-9999", postalCode = "02134" },
            vehicle = new { year = 2025, make = "Hondo", model = "Civix" }, comments = "Called about a Civix",
        };

        var created = await JsonAsync(await user.Client.PostAsJsonAsync("/api/leads", body), HttpStatusCode.Created);
        var leadId = created.GetProperty("leadId").GetGuid();
        Assert.Equal("Created", created.GetProperty("outcome").GetString());

        var (rawFormat, rawStatus, rawSource, leadStatus, hasCustomer) = await ReadAsync(tenantId, async db =>
        {
            var lead = await db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == leadId);
            var raw = await db.Set<LeadRawPayload>().AsNoTracking().SingleAsync(r => r.Id == lead.RawPayloadId);
            return (raw.Format, raw.ProcessingStatus, raw.Source, lead.Status, lead.CustomerId != Guid.Empty);
        });
        Assert.Equal("manual", rawFormat);
        Assert.Equal(LeadRawPayloadStatus.Processed, rawStatus);
        Assert.Equal("manual", rawSource);
        Assert.Equal(LeadStatus.New, leadStatus);
        Assert.True(hasCustomer);

        // Ruling R3: processed in the same transaction, so no crm.lead.received; created is emitted; the SLA job is scheduled.
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
        Assert.Equal(1, await JobCountAsync(tenantId, CrmEvents.FirstResponseDueJob, leadId));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().CountAsync(r => r.ProcessingStatus != LeadRawPayloadStatus.Processed)));

        // The same person entered again (identical body) is its own raw row and, inside 72 h, a linked duplicate (not one deduped raw).
        var again = await JsonAsync(await user.Client.PostAsJsonAsync("/api/leads", body), HttpStatusCode.Created);
        Assert.Equal("Duplicate", again.GetProperty("outcome").GetString());
        Assert.NotEqual(leadId, again.GetProperty("leadId").GetGuid());
        Assert.Equal(2, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().CountAsync()));

        // Validation and scope.
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/leads", new { rooftopId = b, sourceName = "Phone-up", category = "Phone", type = "Sales", person = new { email = "q@x.example" } }),
            HttpStatusCode.NotFound, NotFound);
        var invalid = await ProblemAsync(await user.Client.PostAsJsonAsync("/api/leads", new { rooftopId = a, sourceName = "Phone-up", category = "Phone", type = "Sales", person = new { firstName = "No contact" } }),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(invalid.GetProperty("errors").TryGetProperty("person", out _));
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/leads", new { rooftopId = a, category = "Carrier pigeon", type = "Sales", person = new { email = "q@x.example" } }),
            HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Manual_lead_needs_lead_write()
    {
        var (user, _, a, _) = await UserAtAAsync(Read);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/leads",
            new { rooftopId = a, sourceName = "Walk-in", category = "WalkIn", type = "Sales", person = new { email = "q@x.example" } }), HttpStatusCode.Forbidden, Forbidden);
    }

    // ---------------------------------------------------------------- status

    [Fact]
    public async Task Invalid_status_transition_409()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(Write);
        var (leadId, _, _) = await SeedAsync(tenantId, a);
        var uri = $"/api/leads/{leadId}";

        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Converted" }), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "New" }), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Duplicate" }), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Bad" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Nonsense" }), HttpStatusCode.BadRequest, ValidationFailed);

        // If-Match: required (428) and checked (412).
        await ProblemAsync(await user.Client.SendAsync(Post($"{uri}/status", new { status = "Working" }, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await user.Client.SendAsync(Post($"{uri}/status", new { status = "Working" }, "\"AAAAAAAAAAA=\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        var working = await ActAsync(user, uri, "status", new { status = "Working" });
        await JsonAsync(working, HttpStatusCode.NoContent);
        Assert.NotNull(working.Headers.ETag);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Working" }), HttpStatusCode.Conflict, InvalidTransition);
        await JsonAsync(await ActAsync(user, uri, "status", new { status = "Converted" }), HttpStatusCode.NoContent);
        await ProblemAsync(await ActAsync(user, uri, "status", new { status = "Working" }), HttpStatusCode.Conflict, InvalidTransition);

        // Bad and Lost need a reason; Duplicate -> Working is allowed.
        var (second, _, _) = await SeedAsync(tenantId, a, LeadStatus.Working);
        await ProblemAsync(await ActAsync(user, $"/api/leads/{second}", "status", new { status = "Lost", reason = "  " }), HttpStatusCode.BadRequest, ValidationFailed);
        await JsonAsync(await ActAsync(user, $"/api/leads/{second}", "status", new { status = "Lost", reason = "Bought elsewhere" }), HttpStatusCode.NoContent);
        Assert.Equal(LeadStatus.Lost, await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == second).Select(l => l.Status).SingleAsync()));
        var (dup, _, _) = await SeedAsync(tenantId, a, LeadStatus.Duplicate);
        await JsonAsync(await ActAsync(user, $"/api/leads/{dup}", "status", new { status = "Working" }), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Status_change_on_other_rooftop_is_404_and_needs_lead_write()
    {
        var (reader, tenantId, a, _) = await UserAtAAsync(Read);
        var (atA, _, _) = await SeedAsync(tenantId, a);
        // lead.read only: lead.write is held at no rooftop -> 403.
        await ProblemAsync(await reader.Client.SendAsync(Post($"/api/leads/{atA}/status", new { status = "Working" }, "\"AAAAAAAAAAA=\"")), HttpStatusCode.Forbidden, Forbidden);

        var (writer, tenant2, _, b2) = await UserAtAAsync(Write);
        var (atB, _, _) = await SeedAsync(tenant2, b2);
        await ProblemAsync(await writer.Client.SendAsync(Post($"/api/leads/{atB}/status", new { status = "Working" }, "\"AAAAAAAAAAA=\"")), HttpStatusCode.NotFound, NotFound);
    }

    // ---------------------------------------------------------------- assign

    [Fact]
    public async Task Assign_requires_lead_assign()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(Write);
        var (leadId, _, _) = await SeedAsync(tenantId, a);
        var rep = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);

        var etag = await ETagAsync(user, $"/api/leads/{leadId}");
        await ProblemAsync(await user.Client.SendAsync(Post($"/api/leads/{leadId}/assign", new { userId = rep }, etag)), HttpStatusCode.Forbidden, Forbidden);

        var (manager, tenant2, a2, _) = await UserAtAAsync(WriteAssign);
        var (lead2, customer2, _) = await SeedAsync(tenant2, a2);
        var rep2 = await RepAsync(tenant2, LeadWriteOnly, UserStatus.Active, a2);
        var bdc = await RepAsync(tenant2, LeadWriteOnly, UserStatus.Active, a2);
        await ProblemAsync(await manager.Client.SendAsync(Post($"/api/leads/{lead2}/assign", new { userId = rep2 }, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        var assigned = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead2}", "assign", new { userId = rep2, bdcUserId = bdc }), HttpStatusCode.OK);
        Assert.False(assigned.GetProperty("opportunityMoved").GetBoolean());

        var row = await ReadAsync(tenant2, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == lead2));
        Assert.Equal(rep2, row.AssignedUserId);
        Assert.Equal(bdc, row.BdcUserId);
        var evt = Assert.Single(await OutboxAsync(tenant2, CrmEvents.LeadAssigned));
        Assert.Equal(a2, evt.RooftopId);
        Assert.Equal(lead2, evt.Payload.GetProperty("leadId").GetGuid());
        Assert.Equal(customer2, evt.Payload.GetProperty("customerId").GetGuid());
        Assert.Equal(a2, evt.Payload.GetProperty("rooftopId").GetGuid());
        Assert.Equal(rep2, evt.Payload.GetProperty("assignedUserId").GetGuid());
        Assert.Equal(bdc, evt.Payload.GetProperty("bdcUserId").GetGuid());
        // The manager who assigned it is named, so a person who assigns a lead to themselves is not told of it as news.
        Assert.Equal(manager.UserId, evt.Payload.GetProperty("actorUserId").GetGuid());
        Assert.Equal(
            ["actorUserId", "assignedUserId", "bdcUserId", "customerId", "leadId", "rooftopId"],
            evt.Payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Assign_target_must_have_lead_write_at_rooftop()
    {
        var (manager, tenantId, a, b) = await UserAtAAsync(WriteAssign);
        var (leadId, _, _) = await SeedAsync(tenantId, a);
        var wrongRooftop = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, b);
        var readOnly = await RepAsync(tenantId, Read, UserStatus.Active, a);
        var disabled = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Disabled, a);
        var uri = $"/api/leads/{leadId}";

        foreach (var target in new[] { wrongRooftop, readOnly, disabled, Guid.NewGuid() })
        {
            var problem = await ProblemAsync(await ActAsync(manager, uri, "assign", new { userId = target }), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("userId", out _));
        }

        var bdcProblem = await ProblemAsync(await ActAsync(manager, uri, "assign",
            new { userId = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a), bdcUserId = wrongRooftop }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(bdcProblem.GetProperty("errors").TryGetProperty("bdcUserId", out _));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));

        // Eligibility is read straight from the tables, not the 60 s permission cache: a role granted a moment ago counts at once.
        var fresh = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        await JsonAsync(await ActAsync(manager, uri, "assign", new { userId = fresh }), HttpStatusCode.OK);
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));
    }

    // ---------------------------------------------------------------- opportunities

    [Fact]
    public async Task Lost_requires_reason_and_sets_closed_at()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(Write);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true);
        var uri = $"/api/opportunities/{opp}";

        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Lost" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Lost", lostReason = "   " }), HttpStatusCode.BadRequest, ValidationFailed);
        await JsonAsync(await ActAsync(user, uri, "stage", new { stage = "Lost", lostReason = "Bought elsewhere" }), HttpStatusCode.NoContent);

        var row = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == opp));
        Assert.Equal(OpportunityStage.Lost, row.Stage);
        Assert.Equal("Bought elsewhere", row.LostReason);
        Assert.NotNull(row.ClosedAt);
        Assert.True(Math.Abs((DateTime.UtcNow - row.ClosedAt!.Value).TotalMinutes) < 5);

        // A closed opportunity moves nowhere but back to Contacted.
        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Showed" }), HttpStatusCode.Conflict, InvalidTransition);
    }

    [Fact]
    public async Task Sold_not_settable_here()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true, stage: OpportunityStage.WriteUp);
        await ProblemAsync(await ActAsync(user, $"/api/opportunities/{opp}", "stage", new { stage = "Sold" }), HttpStatusCode.Conflict, SoldViaDealBooking);
        Assert.Equal(OpportunityStage.WriteUp, await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == opp).Select(o => o.Stage).SingleAsync()));
    }

    [Fact]
    public async Task Stage_change_emits_event()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(Write);
        var rep = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var (_, customerId, opp) = await SeedAsync(tenantId, a, opportunity: true, salesperson: rep);
        var uri = $"/api/opportunities/{opp}";

        // Forward to any later non-terminal stage (skipping is fine); same or earlier stage is refused.
        await JsonAsync(await ActAsync(user, uri, "stage", new { stage = "Showed", expectedCloseDate = "2031-02-03" }), HttpStatusCode.NoContent);
        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Contacted" }), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Showed" }), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await ActAsync(user, uri, "stage", new { stage = "Bogus" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.SendAsync(Post($"{uri}/stage", new { stage = "Demo" }, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);

        var row = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == opp));
        Assert.Equal(OpportunityStage.Showed, row.Stage);
        Assert.Equal(new DateOnly(2031, 2, 3), row.ExpectedCloseDate);

        var evt = Assert.Single(await OutboxAsync(tenantId, "crm.opportunity.status_changed"));
        Assert.Equal(a, evt.RooftopId);
        Assert.Equal(opp, evt.Payload.GetProperty("opportunityId").GetGuid());
        Assert.Equal(customerId, evt.Payload.GetProperty("customerId").GetGuid());
        Assert.Equal(a, evt.Payload.GetProperty("rooftopId").GetGuid());
        Assert.Equal("New", evt.Payload.GetProperty("from").GetString());
        Assert.Equal("Showed", evt.Payload.GetProperty("to").GetString());
        Assert.Equal(rep, evt.Payload.GetProperty("salespersonId").GetGuid());
        Assert.Equal(
            ["customerId", "from", "opportunityId", "rooftopId", "salespersonId", "to"],
            evt.Payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Reopening_a_lost_opportunity_needs_lead_assign_and_clears_closed_at()
    {
        var (writer, tenantId, a, _) = await UserAtAAsync(Write);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true, stage: OpportunityStage.Lost);
        var uri = $"/api/opportunities/{opp}";
        await ProblemAsync(await ActAsync(writer, uri, "stage", new { stage = "Contacted" }), HttpStatusCode.Forbidden, Forbidden);
        Assert.NotNull(await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == opp).Select(o => o.ClosedAt).SingleAsync()));

        var manager = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, manager.UserId, WriteAssign, a);
        await JsonAsync(await ActAsync(manager, uri, "stage", new { stage = "Contacted" }), HttpStatusCode.NoContent);
        var row = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == opp));
        Assert.Equal(OpportunityStage.Contacted, row.Stage);
        Assert.Null(row.ClosedAt);
        Assert.Null(row.LostReason);
    }

    [Fact]
    public async Task Opportunity_assign_checks_permission_and_target()
    {
        var (writer, tenantId, a, _) = await UserAtAAsync(Write);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true);
        var rep = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var uri = $"/api/opportunities/{opp}";
        await ProblemAsync(await ActAsync(writer, uri, "assign", new { salespersonId = rep }), HttpStatusCode.Forbidden, Forbidden);

        var (manager, tenant2, a2, b2) = await UserAtAAsync(WriteAssign);
        var (_, _, opp2) = await SeedAsync(tenant2, a2, opportunity: true);
        var good = await RepAsync(tenant2, LeadWriteOnly, UserStatus.Active, a2);
        var wrong = await RepAsync(tenant2, LeadWriteOnly, UserStatus.Active, b2);
        await ProblemAsync(await ActAsync(manager, $"/api/opportunities/{opp2}", "assign", new { salespersonId = wrong }), HttpStatusCode.BadRequest, ValidationFailed);
        await JsonAsync(await ActAsync(manager, $"/api/opportunities/{opp2}", "assign", new { salespersonId = good, managerId = manager.UserId }), HttpStatusCode.NoContent);
        var row = await ReadAsync(tenant2, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == opp2));
        Assert.Equal(good, row.SalespersonId);
        Assert.Equal(manager.UserId, row.ManagerId);
    }

    /// <summary>Final review: salesperson and stage changes decide commission, so Opportunity is audited.</summary>
    [Fact]
    public async Task Opportunity_salesperson_and_stage_changes_are_audited()
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true);
        var rep = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var uri = $"/api/opportunities/{opp}";

        await JsonAsync(await ActAsync(manager, uri, "assign", new { salespersonId = rep }), HttpStatusCode.NoContent);
        await JsonAsync(await ActAsync(manager, uri, "stage", new { stage = "Showed" }), HttpStatusCode.NoContent);

        var updates = await ReadAsync(tenantId, db => db.Set<AuditLog>().AsNoTracking()
            .Where(x => x.EntityId == opp && x.Action == AuditSettings.Update).OrderBy(x => x.At).ToListAsync());
        Assert.Equal(2, updates.Count);
        Assert.All(updates, u => Assert.Equal((manager.UserId, "Opportunity"), (u.UserId!.Value, u.EntityType)));
        Assert.Contains(rep.ToString(), updates[0].AfterJson!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SalespersonId", updates[0].AfterJson!, StringComparison.Ordinal);
        Assert.Contains("Showed", updates[1].AfterJson!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OpportunityStage.Sold)]
    [InlineData(OpportunityStage.Lost)]
    public async Task Closed_opportunity_keeps_its_owner(OpportunityStage stage)
    {
        // Task 17 fix round 1 (I2): the dashboard credits a sale to the owner at close, so a closed opportunity cannot be reassigned.
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var owner = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var other = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var (_, _, opp) = await SeedAsync(tenantId, a, opportunity: true, stage: stage, salesperson: owner);
        await ProblemAsync(await ActAsync(manager, $"/api/opportunities/{opp}", "assign", new { salespersonId = other }), HttpStatusCode.Conflict, InvalidStage);
        var row = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == opp));
        Assert.Equal(owner, row.SalespersonId);
        Assert.Null(row.ManagerId);
    }

    // ---------------------------------------------------------------- first response

    [Fact]
    public async Task First_response_is_recorded_once_and_cancels_the_sla_job()
    {
        var (_, tenantId, a, _) = await UserAtAAsync(Read);
        var (leadId, _, _) = await SeedAsync(tenantId, a);
        await using (var setup = TenantScope.Create(Sql, tenantId))
            await new SqlJobScheduler(setup).ScheduleAsync(CrmEvents.FirstResponseDueJob, leadId, DateTime.UtcNow.AddMinutes(15), Ct);
        Assert.Equal(1, await JobCountAsync(tenantId, CrmEvents.FirstResponseDueJob, leadId));

        var first = new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(TimeProvider.System), null!,
                new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance), TimeProvider.System);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.True(await service.RecordFirstResponseAsync(leadId, first));
            Assert.False(await service.RecordFirstResponseAsync(leadId, first.AddHours(1)));
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(first, await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));
        Assert.Equal(0, await JobCountAsync(tenantId, CrmEvents.FirstResponseDueJob, leadId));
    }

    // ---------------------------------------------------------------- reprocess

    private const string GoodAdf = """
        <?xml version="1.0" encoding="UTF-8"?>
        <adf><prospect><id source="AutoTrader">T-{0}</id>
        <vehicle interest="buy" status="new"><year>2025</year><make>Hondo</make><model>Civix</model></vehicle>
        <customer><contact><name part="first">Pat</name><name part="last">Doe</name><email>{1}</email></contact></customer>
        <provider><name>AutoTrader</name></provider>
        </prospect></adf>
        """;

    private async Task<Guid> RejectedRawAsync(Guid tenantId, Guid rooftopId, string format, byte[] bytes, string reason = "xml")
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var result = await new LeadIntake(TimeProvider.System).AcceptAsync(db,
            new IntakeInput(rooftopId, format, format == "adf" ? "adf-http" : "adf-email", bytes, null, reason, null), Ct);
        Assert.Equal(LeadRawPayloadStatus.Rejected, result.Status);
        return result.RawPayloadId;
    }

    [Fact]
    public async Task Reprocess_rejected_raw_after_fix()
    {
        var (admin, tenantId, a, _) = await UserAtAAsync(["crm.configure"]);
        var adf = Encoding.UTF8.GetBytes(string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"fix{Guid.NewGuid():N}@x.example"));
        var rawId = await RejectedRawAsync(tenantId, a, "adf", adf);

        // Needs crm.configure; no body is needed (the rooftop is the stored one).
        var (plain, _, _, _) = await UserAtAAsync(Write);
        await ProblemAsync(await plain.Client.PostAsync($"/api/leads/raw/{rawId}/reprocess", null), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await admin.Client.PostAsync($"/api/leads/raw/{Guid.NewGuid()}/reprocess", null), HttpStatusCode.NotFound, NotFound);

        var ok = await JsonAsync(await admin.Client.PostAsync($"/api/leads/raw/{rawId}/reprocess", null), HttpStatusCode.Accepted);
        Assert.Equal(rawId, ok.GetProperty("rawPayloadId").GetGuid());

        var raw = await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().SingleAsync(r => r.Id == rawId));
        Assert.Equal(LeadRawPayloadStatus.Received, raw.ProcessingStatus);
        Assert.Null(raw.RejectReason);
        Assert.NotNull(raw.ParsedJson);
        var received = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Equal(rawId, received.Payload.GetProperty("rawPayloadId").GetGuid());
        Assert.Equal(a, received.Payload.GetProperty("rooftopId").GetGuid());
        Assert.Equal(1, await JobCountAsync(tenantId, CrmEvents.ReconcileJob, rawId));

        // No longer Rejected: 409.
        await ProblemAsync(await admin.Client.PostAsync($"/api/leads/raw/{rawId}/reprocess", null), HttpStatusCode.Conflict, Conflict);
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }

    [Fact]
    public async Task Reprocess_uses_stored_rooftop()
    {
        // The caller configures both rooftops, but the payload was received for B: it is reprocessed for B whatever the caller does.
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Pipe");
        var admin = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, admin.UserId, ["crm.configure"], a, b);
        var adf = Encoding.UTF8.GetBytes(string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"stored{Guid.NewGuid():N}@x.example"));
        var rawId = await RejectedRawAsync(tenantId, b, "adf", adf);
        Assert.Equal(b, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == rawId).Select(r => r.RooftopId).SingleAsync()));

        await JsonAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = a }), HttpStatusCode.Accepted);
        var received = Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
        Assert.Equal(b, received.Payload.GetProperty("rooftopId").GetGuid());
        Assert.Equal(b, received.RooftopId);

        // Intake stores the rooftop on accepted rows too.
        await using var db = TenantScope.Create(Sql, tenantId);
        var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db, new IntakeInput(a, "adf", "adf-http", adf[..^1],
            new LeadReceived(1, Guid.Empty, a, "S", LeadSourceCategory.Internet, LeadType.Sales, null, new LeadPerson("P", "Q", "q@x.example", null, null), null, null, null, null, null),
            null, null), Ct);
        Assert.Equal(a, await ReadAsync(tenantId, d => d.Set<LeadRawPayload>().Where(r => r.Id == accepted.RawPayloadId).Select(r => r.RooftopId).SingleAsync()));
    }

    [Fact]
    public async Task Reprocess_other_rooftops_raw_is_404()
    {
        var (admin, tenantId, a, b) = await UserAtAAsync(["crm.configure"]);
        var adf = () => Encoding.UTF8.GetBytes(string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"o{Guid.NewGuid():N}@x.example"));
        var rejectedAtB = await RejectedRawAsync(tenantId, b, "adf", adf());
        var processedAtB = await RejectedRawAsync(tenantId, b, "adf", adf());
        var unstamped = await RejectedRawAsync(tenantId, a, "adf", adf());
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
        {
            Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE crm.LeadRawPayload SET ProcessingStatus = N'Processed' WHERE Id = @id", ("@id", processedAtB)));
            Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE crm.LeadRawPayload SET RooftopId = NULL WHERE Id = @id", ("@id", unstamped)));
        }

        // Another rooftop's payload answers 404 whatever its state (no 409/422 probing), and so does one with no stored rooftop.
        foreach (var id in new[] { rejectedAtB, processedAtB, unstamped })
            await ProblemAsync(await admin.Client.PostAsync($"/api/leads/raw/{id}/reprocess", null), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(LeadRawPayloadStatus.Rejected, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == rejectedAtB).Select(r => r.ProcessingStatus).SingleAsync()));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }

    [Fact]
    public async Task Reprocess_still_rejected_is_422_with_reason_and_email_format_extracts_adf()
    {
        var (admin, tenantId, a, _) = await UserAtAAsync(["crm.configure"]);
        var rawId = await RejectedRawAsync(tenantId, a, "adf", Encoding.UTF8.GetBytes("<adf><prospect>"));
        var problem = await ProblemAsync(await admin.Client.PostAsync($"/api/leads/raw/{rawId}/reprocess", null),
            HttpStatusCode.UnprocessableEntity, AdfRejected);
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("reason").GetString()));
        Assert.Equal(LeadRawPayloadStatus.Rejected, (await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == rawId).Select(r => r.ProcessingStatus).SingleAsync())));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadReceived));

        // A stored whole email (format "email", rejected "no-adf" back then): the ADF is extracted from the MIME now.
        var adf = string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"mail{Guid.NewGuid():N}@x.example");
        var mime = $"From: provider@x.example\r\nTo: leads@dealer.example\r\nSubject: Lead\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{adf}";
        var mailRaw = await RejectedRawAsync(tenantId, a, "email", Encoding.UTF8.GetBytes(mime), "no-adf");
        await JsonAsync(await admin.Client.PostAsync($"/api/leads/raw/{mailRaw}/reprocess", null), HttpStatusCode.Accepted);
        Assert.Equal(LeadRawPayloadStatus.Received, (await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == mailRaw).Select(r => r.ProcessingStatus).SingleAsync())));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }

    // ---------------------------------------------------------------- manual entry: deadlock retry

    /// <summary>A real SqlException 1205 (they cannot be constructed): two sessions deadlocking on two tenant rows.</summary>
    private async Task<Microsoft.Data.SqlClient.SqlException> CaptureDeadlockAsync(Guid tenantId)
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
        var e = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Db.ExecAsync(c1, "UPDATE crm.Customer SET FirstName = N'1' WHERE Id = @id", ("@id", y)));
        await t2;
        Assert.Equal(1205, e.Number);
        return e;
    }

    [Fact]
    public async Task Manual_entry_retries_a_deadlock_and_leaves_one_raw_row_and_one_lead()
    {
        var (_, tenantId, a, _) = await UserAtAAsync(Write);
        var deadlock = await CaptureDeadlockAsync(tenantId);
        var processor = _api.Services.GetRequiredService<LeadProcessor>();
        var attempts = 0;
        processor.Checkpoint = (step, _, _) =>
        {
            // First attempt: the raw row and the customer are written in the transaction, then this attempt is chosen as the victim.
            if (step == "after-route" && ++attempts == 1)
                throw deadlock;
            return Task.CompletedTask;
        };

        try
        {
            ManualLeadResult result;
            await using (var db = TenantScope.Create(Sql, tenantId))
            {
                var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(TimeProvider.System), processor,
                    _api.Services.GetRequiredService<EnrollmentService>(), TimeProvider.System);
                result = await service.CreateManualAsync(new LeadReceived(1, Guid.Empty, a, "Phone-up", LeadSourceCategory.Phone, LeadType.Sales, null,
                    new LeadPerson("Dee", "Lock", "dee@x.example", null, null), null, null, null, null, null), Ct);
            }

            Assert.Equal(2, attempts);
            Assert.Equal(LeadProcessingOutcome.Created, result.Outcome);
            Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().CountAsync()));
            Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
            Assert.Equal(result.LeadId, await ReadAsync(tenantId, db => db.Set<Lead>().Select(l => l.Id).SingleAsync()));
            Assert.Equal(LeadRawPayloadStatus.Processed, await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Select(r => r.ProcessingStatus).SingleAsync()));
            Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));
            Assert.Equal(1, await JobCountAsync(tenantId, CrmEvents.FirstResponseDueJob, result.LeadId));
        }
        finally
        {
            processor.Checkpoint = null;
        }
    }

    // ---------------------------------------------------------------- consent basis

    [Fact]
    public async Task Consent_basis_is_set_by_the_path_never_the_caller()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(Write);

        // Phone-up / manual entry: Verbal, even if the caller claims otherwise (unknown body fields are ignored).
        var manual = await JsonAsync(await user.Client.PostAsJsonAsync("/api/leads", new
        {
            rooftopId = a, sourceName = "Phone-up", category = "Phone", type = "Sales", basis = "Written", formSubmissionId = Guid.NewGuid(),
            person = new { firstName = "Vera", lastName = "Bal", phone = "(555) 010-7777" },
            consent = new { channel = "Sms", contactPoint = "(555) 010-7777", textShown = "Said texting is fine on the phone", capturedAt = DateTime.UtcNow.AddMinutes(-1), basis = "Written" },
        }), HttpStatusCode.Created);
        var customerId = await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == manual.GetProperty("leadId").GetGuid()).Select(l => l.CustomerId).SingleAsync());
        var verbal = await ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.CustomerId == customerId));
        Assert.Equal(ConsentBasis.Verbal, verbal.Basis);
        Assert.StartsWith("lead-raw:", verbal.EvidenceRef);

        // A web form lead (it carries the form submission, produced inside the platform by Plan 4): Written, evidence form:{id}.
        var form = Guid.NewGuid();
        var processor = _api.Services.GetRequiredService<LeadProcessor>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var lead = new LeadReceived(1, Guid.Empty, a, "Website", LeadSourceCategory.Internet, LeadType.Sales, null,
                new LeadPerson("Web", "Form", null, "+15550108888", null), null, null, null, form,
                new LeadConsent(ContactChannel.Sms, "+15550108888", "I agree to texts", DateTime.UtcNow.AddMinutes(-2)));
            var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db,
                new IntakeInput(a, "form", "website", Encoding.UTF8.GetBytes("{\"f\":\"" + form + "\"}"), lead, null, "web:" + form), IntakeOptions.Manual, Ct);
            await processor.ProcessAsync(db, accepted.Lead!, Ct);
        }

        var written = await ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.ContactPoint == "+15550108888"));
        Assert.Equal(ConsentBasis.Written, written.Basis);
        Assert.Equal($"form:{form}", written.EvidenceRef);
    }

    // ---------------------------------------------------------------- assignment cascade (U3)

    private async Task<(Guid Owner, Guid NewRep, Guid Lead, Guid Opportunity)> CascadeAsync(
        SignedInUser manager, Guid tenantId, Guid a, Guid? opportunityOwner, bool ownedByPrevious, OpportunityStage stage = OpportunityStage.Contacted)
    {
        var previous = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var newRep = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var (leadId, _, oppId) = await SeedAsync(tenantId, a, opportunity: true, stage: stage,
            salesperson: ownedByPrevious ? previous : opportunityOwner);
        await using var db = TenantScope.Create(Sql, tenantId);
        var lead = await db.Set<Lead>().SingleAsync(l => l.Id == leadId);
        lead.AssignedUserId = previous;
        await db.SaveChangesAsync();
        _ = manager;
        return (previous, newRep, leadId, oppId!.Value);
    }

    private Task<Guid?> OwnerAsync(Guid tenantId, Guid opportunityId) =>
        ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == opportunityId).Select(o => o.SalespersonId).SingleAsync());

    [Fact]
    public async Task Reassigning_a_lead_moves_an_unowned_opportunity()
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (_, newRep, lead, opp) = await CascadeAsync(manager, tenantId, a, null, ownedByPrevious: false);
        var answer = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead}", "assign", new { userId = newRep }), HttpStatusCode.OK);
        Assert.True(answer.GetProperty("opportunityMoved").GetBoolean());
        Assert.Equal(newRep, await OwnerAsync(tenantId, opp));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadAssigned));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.OpportunityStatusChanged));
    }

    [Fact]
    public async Task Reassigning_a_lead_moves_an_opportunity_owned_by_the_previous_assignee()
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (_, newRep, lead, opp) = await CascadeAsync(manager, tenantId, a, null, ownedByPrevious: true);
        var answer = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead}", "assign", new { userId = newRep }), HttpStatusCode.OK);
        Assert.True(answer.GetProperty("opportunityMoved").GetBoolean());
        Assert.Equal(newRep, await OwnerAsync(tenantId, opp));
    }

    [Fact]
    public async Task Reassigning_a_lead_leaves_a_diverged_opportunity()
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var other = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var (_, newRep, lead, opp) = await CascadeAsync(manager, tenantId, a, other, ownedByPrevious: false);
        var answer = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead}", "assign", new { userId = newRep }), HttpStatusCode.OK);
        Assert.False(answer.GetProperty("opportunityMoved").GetBoolean());
        Assert.Equal(other, await OwnerAsync(tenantId, opp));
    }

    [Theory]
    [InlineData(OpportunityStage.Sold)]
    [InlineData(OpportunityStage.Lost)]
    public async Task Reassigning_a_lead_leaves_a_closed_opportunity(OpportunityStage stage)
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (previous, newRep, lead, opp) = await CascadeAsync(manager, tenantId, a, null, ownedByPrevious: true, stage);
        var answer = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead}", "assign", new { userId = newRep }), HttpStatusCode.OK);
        Assert.False(answer.GetProperty("opportunityMoved").GetBoolean());
        Assert.Equal(previous, await OwnerAsync(tenantId, opp));
    }

    [Fact]
    public async Task A_bdc_only_change_never_touches_the_opportunity()
    {
        var (manager, tenantId, a, _) = await UserAtAAsync(WriteAssign);
        var (previous, _, lead, opp) = await CascadeAsync(manager, tenantId, a, null, ownedByPrevious: true);
        var bdc = await RepAsync(tenantId, LeadWriteOnly, UserStatus.Active, a);
        var answer = await JsonAsync(await ActAsync(manager, $"/api/leads/{lead}", "assign", new { userId = previous, bdcUserId = bdc }), HttpStatusCode.OK);
        Assert.False(answer.GetProperty("opportunityMoved").GetBoolean());
        Assert.Equal(previous, await OwnerAsync(tenantId, opp));
    }
}
