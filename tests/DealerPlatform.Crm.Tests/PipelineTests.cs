using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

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
            db.Add(new User { Id = id, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = "Rep", Status = status });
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
        await JsonAsync(await ActAsync(manager, $"/api/leads/{lead2}", "assign", new { userId = rep2, bdcUserId = bdc }), HttpStatusCode.NoContent);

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
        Assert.Equal(
            ["assignedUserId", "bdcUserId", "customerId", "leadId", "rooftopId"],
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
        await JsonAsync(await ActAsync(manager, uri, "assign", new { userId = fresh }), HttpStatusCode.NoContent);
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
            var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(TimeProvider.System), null!, TimeProvider.System);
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
        var (admin, tenantId, a, b) = await UserAtAAsync(["crm.configure"]);
        var adf = Encoding.UTF8.GetBytes(string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"fix{Guid.NewGuid():N}@x.example"));
        var rawId = await RejectedRawAsync(tenantId, a, "adf", adf);

        // Needs crm.configure, and the rooftop it is reprocessed for must be one the caller configures.
        var (plain, _, _, _) = await UserAtAAsync(Write);
        await ProblemAsync(await plain.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = a }), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = b }), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{Guid.NewGuid()}/reprocess", new { rooftopId = a }), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { }), HttpStatusCode.BadRequest, ValidationFailed);

        var ok = await JsonAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = a }), HttpStatusCode.Accepted);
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
        await ProblemAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = a }), HttpStatusCode.Conflict, Conflict);
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }

    [Fact]
    public async Task Reprocess_still_rejected_is_422_with_reason_and_email_format_extracts_adf()
    {
        var (admin, tenantId, a, _) = await UserAtAAsync(["crm.configure"]);
        var rawId = await RejectedRawAsync(tenantId, a, "adf", Encoding.UTF8.GetBytes("<adf><prospect>"));
        var problem = await ProblemAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{rawId}/reprocess", new { rooftopId = a }),
            HttpStatusCode.UnprocessableEntity, AdfRejected);
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("reason").GetString()));
        Assert.Equal(LeadRawPayloadStatus.Rejected, (await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == rawId).Select(r => r.ProcessingStatus).SingleAsync())));
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.LeadReceived));

        // A stored whole email (format "email", rejected "no-adf" back then): the ADF is extracted from the MIME now.
        var adf = string.Format(GoodAdf, Guid.NewGuid().ToString("N"), $"mail{Guid.NewGuid():N}@x.example");
        var mime = $"From: provider@x.example\r\nTo: leads@dealer.example\r\nSubject: Lead\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{adf}";
        var mailRaw = await RejectedRawAsync(tenantId, a, "email", Encoding.UTF8.GetBytes(mime), "no-adf");
        await JsonAsync(await admin.Client.PostAsJsonAsync($"/api/leads/raw/{mailRaw}/reprocess", new { rooftopId = a }), HttpStatusCode.Accepted);
        Assert.Equal(LeadRawPayloadStatus.Received, (await ReadAsync(tenantId, db => db.Set<LeadRawPayload>().Where(r => r.Id == mailRaw).Select(r => r.ProcessingStatus).SingleAsync())));
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadReceived));
    }
}
