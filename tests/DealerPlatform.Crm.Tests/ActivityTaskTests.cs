using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 10: activities (calls, notes, ...), the customer timeline and the task (to-do) API.</summary>
[Collection("platform")]
public sealed class ActivityTaskTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string InvalidTransition = "https://dealer-platform/errors/invalid-transition";

    private static readonly string[] LeadWrite = ["lead.read", "lead.write"];
    private static readonly string[] LeadAssign = ["lead.read", "lead.write", "lead.assign"];
    private static readonly string[] TimelineReader = ["customer.read", "lead.read"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private async Task<(SignedInUser User, Guid TenantId, Guid A, Guid B)> UserAtAAsync(string[] permissions)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "ActTask");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, a);
        return (user, tenantId, a, b);
    }

    private async Task<SignedInUser> ExtraUserAsync(Guid tenantId, string[] permissions, params Guid[] rooftops)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, rooftops);
        return user;
    }

    private async Task<(Guid LeadId, Guid CustomerId, Guid OpportunityId)> SeedLeadAsync(Guid tenantId, Guid rooftopId, Guid? customerId = null)
    {
        var customer = customerId ?? await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Doe", [$"p{Guid.NewGuid():N}@x.example"]);
        await using var db = TenantScope.Create(Sql, tenantId);
        var source = new LeadSource { TenantId = tenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
        db.Add(source);
        var lead = new Lead
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customer, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = DateTime.UtcNow,
        };
        db.Add(lead);
        var opp = new Opportunity { TenantId = tenantId, RooftopId = rooftopId, CustomerId = customer, LeadId = lead.Id, Stage = OpportunityStage.New };
        db.Add(opp);
        await db.SaveChangesAsync();
        return (lead.Id, customer, opp.Id);
    }

    private async Task<Guid> SeedActivityAsync(
        Guid tenantId, Guid customerId, DateTime at, Guid? leadId = null, Guid? opportunityId = null, string body = "seeded", Guid? id = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var activity = new Activity
        {
            Id = id ?? Guid.NewGuid(), TenantId = tenantId, CustomerId = customerId, LeadId = leadId, OpportunityId = opportunityId,
            Kind = ActivityKind.Note, Body = body, OccurredAt = at,
        };
        db.Add(activity);
        await db.SaveChangesAsync();
        return activity.Id;
    }

    private async Task<Guid> SeedMessageAsync(Guid tenantId, Guid customerId, DateTime at, Guid? rooftopId = null, Guid? id = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        // Task 12: one live conversation per (customer, channel, rooftop): reuse it.
        var conversation = rooftopId is null ? null
            : await db.Set<Conversation>().FirstOrDefaultAsync(c => c.CustomerId == customerId && c.Channel == ContactChannel.Sms && c.RooftopId == rooftopId);
        if (conversation is null)
        {
            conversation = new Conversation { TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, RooftopId = rooftopId, LastMessageAt = at };
            db.Add(conversation);
        }
        var message = new Message
        {
            Id = id ?? Guid.NewGuid(), TenantId = tenantId, ConversationId = conversation.Id, Direction = Direction.Inbound, Body = "hello",
            DeliveryStatus = DeliveryStatus.Received, SentAt = at,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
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

    private static HttpRequestMessage Post(string uri, object? body, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body ?? new { }) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    private static async Task<string> TaskETagAsync(SignedInUser user, Guid taskId)
    {
        var response = await user.Client.GetAsync($"/api/tasks/{taskId}");
        await JsonAsync(response, HttpStatusCode.OK);
        return response.Headers.ETag!.Tag;
    }

    private static async Task<HttpResponseMessage> TaskActAsync(SignedInUser user, Guid taskId, string action, object? body = null) =>
        await user.Client.SendAsync(Post($"/api/tasks/{taskId}/{action}", body, await TaskETagAsync(user, taskId)));

    private static async Task<Guid> CreateTaskAsync(SignedInUser user, object body)
    {
        var created = await JsonAsync(await user.Client.PostAsJsonAsync("/api/tasks", body), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private static string Iso(DateTime utc) => utc.ToString("O");

    // ---------------------------------------------------------------- activities

    [Fact]
    public async Task Outbound_call_sets_first_response_once()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(LeadWrite);
        var (leadId, customerId, _) = await SeedLeadAsync(tenantId, a);
        var first = DateTime.UtcNow.AddMinutes(-30);

        // An inbound call and a note are not a response.
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities",
            new { kind = "Call", direction = "Inbound", leadId, occurredAt = Iso(first.AddMinutes(-5)) }), HttpStatusCode.Created);
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", body = "n", leadId }), HttpStatusCode.Created);
        Assert.Null(await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));

        var created = await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities",
            new { kind = "Call", direction = "Outbound", outcome = "Left voicemail", durationSeconds = 42, body = "vm", leadId, occurredAt = Iso(first) }),
            HttpStatusCode.Created);
        var activityId = created.GetProperty("id").GetGuid();
        var stored = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(x => x.Id == activityId));
        Assert.Equal(customerId, stored.CustomerId); // taken from the lead, so it shows on the customer's timeline
        Assert.Equal(leadId, stored.LeadId);
        Assert.Equal(ActivityKind.Call, stored.Kind);
        Assert.Equal(Direction.Outbound, stored.Direction);
        Assert.Equal(42, stored.DurationSeconds);
        Assert.Equal(user.UserId, stored.UserId);
        Assert.Equal(first, (await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()))!.Value, TimeSpan.FromMilliseconds(5));

        // A later outbound email does not move it.
        var firstStored = await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync());
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Email", direction = "Outbound", leadId }), HttpStatusCode.Created);
        Assert.Equal(firstStored, await ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));
    }

    [Fact]
    public async Task Activity_requires_a_link()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(LeadWrite);
        var (leadAtB, _, oppAtB) = await SeedLeadAsync(tenantId, b);
        var (leadAtA, customerId, oppAtA) = await SeedLeadAsync(tenantId, a);

        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", body = "x" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Nope", leadId = leadAtA }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "TaskCompleted", leadId = leadAtA }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId = leadAtA, customerId = Guid.NewGuid() }),
            HttpStatusCode.BadRequest, ValidationFailed);

        // A rooftop outside lead.write scope is 404; so is a lead or opportunity that does not exist.
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId = leadAtB }), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", opportunityId = oppAtB }), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId = Guid.NewGuid() }), HttpStatusCode.NotFound, NotFound);
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", opportunityId = oppAtA }), HttpStatusCode.Created);

        // Customer-only needs customer.write, which this user lacks.
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", customerId }), HttpStatusCode.Forbidden, Forbidden);

        var writer = await ExtraUserAsync(tenantId, ["customer.write"], a);
        await JsonAsync(await writer.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", customerId, body = "met at the show" }), HttpStatusCode.Created);
        await ProblemAsync(await writer.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", customerId = Guid.NewGuid() }), HttpStatusCode.NotFound, NotFound);
        // ... and cannot reach a lead's activities without lead.write.
        await ProblemAsync(await writer.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId = leadAtA }), HttpStatusCode.Forbidden, Forbidden);

        // Neither permission: refused by the route.
        var nobody = await ExtraUserAsync(tenantId, ["lead.read"], a);
        await ProblemAsync(await nobody.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", customerId }), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Future_activity_rejected()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(LeadWrite);
        var (leadId, _, _) = await SeedLeadAsync(tenantId, a);

        var problem = await ProblemAsync(await user.Client.PostAsJsonAsync("/api/activities",
            new { kind = "Note", leadId, occurredAt = Iso(DateTime.UtcNow.AddMinutes(10)) }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("occurredAt", out _));
        // Within the 5 minute clock-skew allowance it is accepted; with no occurredAt it defaults to now.
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId, occurredAt = Iso(DateTime.UtcNow.AddMinutes(4)) }),
            HttpStatusCode.Created);
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities", new { kind = "Note", leadId }), HttpStatusCode.Created);
    }

    // ---------------------------------------------------------------- timeline

    [Fact]
    public async Task Timeline_merges_and_pages()
    {
        var (user, tenantId, a, _) = await UserAtAAsync(TimelineReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Tim", "Line");
        var other = await CrmTestData.CustomerAsync(Sql, tenantId, "Else", "Where");
        var t0 = new DateTime(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var expected = new List<(string Type, Guid Id, DateTime At)>();
        // Three activities and three messages interleaved, with two exact ties (an activity and a message at the same instant).
        for (var i = 0; i < 3; i++)
        {
            var at = t0.AddMinutes(i * 10);
            expected.Add(("Activity", await SeedActivityAsync(tenantId, customerId, at), at));
            var messageAt = i == 1 ? at : at.AddMinutes(5); // i == 1 ties with its activity
            expected.Add(("Message", await SeedMessageAsync(tenantId, customerId, messageAt), messageAt));
        }
        expected.Add(("Activity", await SeedActivityAsync(tenantId, customerId, t0.AddMinutes(10)), t0.AddMinutes(10))); // a third row at the tie instant
        await SeedActivityAsync(tenantId, other, t0.AddMinutes(1));                                                  // another customer's: never shown

        var seen = new List<(string Type, Guid Id, DateTime At)>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var uri = $"/api/customers/{customerId}/timeline?take=2" + (cursor is null ? "" : $"&before={Uri.EscapeDataString(cursor)}");
            var page = await JsonAsync(await user.Client.GetAsync(uri), HttpStatusCode.OK);
            var items = page.GetProperty("items").EnumerateArray().ToList();
            Assert.True(items.Count <= 2);
            seen.AddRange(items.Select(i => (i.GetProperty("type").GetString()!, i.GetProperty("id").GetGuid(), i.GetProperty("at").GetDateTime().ToUniversalTime())));
            cursor = page.GetProperty("nextBefore").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextBefore").GetString();
            Assert.True(++pages < 20, "paging did not terminate");
        }
        while (cursor is not null);

        Assert.Equal(7, seen.Count);
        Assert.Equal(expected.Select(e => e.Id).Order(), seen.Select(s => s.Id).Order()); // every row once, none twice
        Assert.Equal(seen.Select(s => s.At).OrderDescending(), seen.Select(s => s.At));  // newest first across both sources
        Assert.Contains(seen, s => s.Type == "Message");
        Assert.Contains(seen, s => s.Type == "Activity");

        // A plain timestamp cursor is strictly older.
        var older = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/timeline?before={Uri.EscapeDataString(Iso(t0.AddMinutes(10)))}"), HttpStatusCode.OK);
        Assert.Equal(expected.Count(e => e.At < t0.AddMinutes(10)), older.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, older.GetProperty("nextBefore").ValueKind);

        await ProblemAsync(await user.Client.GetAsync($"/api/customers/{customerId}/timeline?take=101"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync($"/api/customers/{customerId}/timeline?take=0"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync($"/api/customers/{customerId}/timeline?before=garbage"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync($"/api/customers/{Guid.NewGuid()}/timeline"), HttpStatusCode.NotFound, NotFound);
        _ = a;
    }

    [Fact]
    public async Task Timeline_omits_other_rooftop_items()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(TimelineReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Roof", "Top");
        var (leadA, _, oppA) = await SeedLeadAsync(tenantId, a, customerId);
        var (leadB, _, oppB) = await SeedLeadAsync(tenantId, b, customerId);
        var now = DateTime.UtcNow;
        var visible = new[]
        {
            await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-1), body: "customer-only"),
            await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-2), leadId: leadA),
            await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-3), opportunityId: oppA),
            await SeedMessageAsync(tenantId, customerId, now.AddMinutes(-4)),                 // conversation with no rooftop: tenant-wide
            await SeedMessageAsync(tenantId, customerId, now.AddMinutes(-5), rooftopId: a),
        };
        await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-6), leadId: leadB);
        await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-7), opportunityId: oppB);
        await SeedActivityAsync(tenantId, customerId, now.AddMinutes(-8), leadId: leadA, opportunityId: oppB); // one link in scope, one not: hidden
        await SeedMessageAsync(tenantId, customerId, now.AddMinutes(-9), rooftopId: b);

        var page = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/timeline"), HttpStatusCode.OK);
        Assert.Equal(visible.Order(), page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Order());

        // A caller with customer.read only (no lead.read) sees customer-only activities and rooftop-free messages, never lead-linked ones.
        var reader = await ExtraUserAsync(tenantId, ["customer.read"], a);
        var narrow = await JsonAsync(await reader.Client.GetAsync($"/api/customers/{customerId}/timeline"), HttpStatusCode.OK);
        Assert.Equal(new[] { visible[0], visible[3], visible[4] }.Order(), narrow.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Order());
    }

    // ---------------------------------------------------------------- tasks

    [Fact]
    public async Task Complete_task_logs_activity()
    {
        var (user, tenantId, a, b) = await UserAtAAsync(LeadWrite);
        var (leadId, customerId, _) = await SeedLeadAsync(tenantId, a);
        var (leadAtB, _, _) = await SeedLeadAsync(tenantId, b);

        // Create: needs a link, valid enums, a lead in write scope.
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/tasks", new { title = "Call back", type = "Call", priority = "High" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/tasks", new { title = "", type = "Call", priority = "High", leadId }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/tasks", new { title = "x", type = "Fax", priority = "High", leadId }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/tasks", new { title = "x", type = "Call", priority = "High", leadId = leadAtB }), HttpStatusCode.NotFound, NotFound);

        var due = DateTime.UtcNow.AddDays(1);
        var response = await user.Client.PostAsJsonAsync("/api/tasks", new { title = "Call back", type = "Call", priority = "High", dueAt = Iso(due), leadId });
        var taskId = (await JsonAsync(response, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.NotNull(response.Headers.ETag);
        var task = await ReadAsync(tenantId, db => db.Set<CrmTask>().AsNoTracking().SingleAsync(t => t.Id == taskId));
        Assert.Equal(user.UserId, task.AssignedUserId); // defaults to the caller
        Assert.Equal(customerId, task.CustomerId);       // taken from the lead
        Assert.Equal(TaskStatus.Open, task.Status);

        // Listing: own open tasks.
        var list = await JsonAsync(await user.Client.GetAsync("/api/tasks?assignedTo=me&status=Open"), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(taskId, list.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(1, (await JsonAsync(await user.Client.GetAsync($"/api/tasks?dueBefore={Uri.EscapeDataString(Iso(due.AddHours(1)))}"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await JsonAsync(await user.Client.GetAsync($"/api/tasks?dueBefore={Uri.EscapeDataString(Iso(due.AddHours(-1)))}"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        await ProblemAsync(await user.Client.GetAsync("/api/tasks?status=Nope"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync("/api/tasks?pageSize=101"), HttpStatusCode.BadRequest, ValidationFailed);

        // If-Match: missing is 428, stale is 412.
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/tasks/{taskId}/complete", new { }), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        var etag = await TaskETagAsync(user, taskId);
        await ProblemAsync(await user.Client.SendAsync(Post($"/api/tasks/{taskId}/complete", new { }, "\"AAAAAAAAAAA=\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        var done = await user.Client.SendAsync(Post($"/api/tasks/{taskId}/complete", new { outcome = "Reached, test drive booked" }, etag));
        await JsonAsync(done, HttpStatusCode.NoContent);
        Assert.NotNull(done.Headers.ETag);

        var after = await ReadAsync(tenantId, db => db.Set<CrmTask>().AsNoTracking().SingleAsync(t => t.Id == taskId));
        Assert.Equal(TaskStatus.Completed, after.Status);
        Assert.NotNull(after.CompletedAt);
        var activity = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(x => x.Kind == ActivityKind.TaskCompleted && x.LeadId == leadId));
        Assert.Equal(customerId, activity.CustomerId);
        Assert.Equal("Reached, test drive booked", activity.Outcome);
        Assert.Equal(user.UserId, activity.UserId);
        Assert.Equal(after.CompletedAt!.Value, activity.OccurredAt, TimeSpan.FromMilliseconds(5));

        // Completing again, or cancelling a completed task, is a conflict; the new activity is not duplicated.
        await ProblemAsync(await TaskActAsync(user, taskId, "complete"), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await TaskActAsync(user, taskId, "cancel"), HttpStatusCode.Conflict, InvalidTransition);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Activity>().CountAsync(x => x.Kind == ActivityKind.TaskCompleted && x.LeadId == leadId)));

        // Cancel an open one: no activity.
        var second = await CreateTaskAsync(user, new { title = "Maybe", type = "Other", priority = "Low", customerId });
        await JsonAsync(await TaskActAsync(user, second, "cancel"), HttpStatusCode.NoContent);
        Assert.Equal(TaskStatus.Cancelled, await ReadAsync(tenantId, db => db.Set<CrmTask>().Where(t => t.Id == second).Select(t => t.Status).SingleAsync()));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Activity>().CountAsync(x => x.Kind == ActivityKind.TaskCompleted && x.CustomerId == customerId)));
    }

    [Fact]
    public async Task Other_users_tasks_need_lead_assign()
    {
        var (rep, tenantId, a, b) = await UserAtAAsync(LeadWrite);
        var manager = await ExtraUserAsync(tenantId, LeadAssign, a);
        var otherRep = await ExtraUserAsync(tenantId, LeadWrite, a);
        var repAtB = await ExtraUserAsync(tenantId, LeadWrite, b);
        var (leadId, customerId, _) = await SeedLeadAsync(tenantId, a);
        var (leadAtB, _, _) = await SeedLeadAsync(tenantId, b);

        var mine = await CreateTaskAsync(rep, new { title = "Mine", type = "Call", priority = "Normal", leadId });
        var theirs = await CreateTaskAsync(otherRep, new { title = "Theirs", type = "Call", priority = "Normal", leadId });
        var theirsCustomerOnly = await CreateTaskAsync(otherRep, new { title = "Theirs 2", type = "Email", priority = "Normal", customerId });

        // Listing: another user's tasks need lead.assign (403, not an empty list).
        await ProblemAsync(await rep.Client.GetAsync($"/api/tasks?assignedTo={otherRep.UserId}"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await rep.Client.GetAsync("/api/tasks?assignedTo=nobody"), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal(mine, Assert.Single((await JsonAsync(await rep.Client.GetAsync("/api/tasks"), HttpStatusCode.OK)).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var theirList = await JsonAsync(await manager.Client.GetAsync($"/api/tasks?assignedTo={otherRep.UserId}"), HttpStatusCode.OK);
        Assert.Equal(new[] { theirs, theirsCustomerOnly }.Order(), theirList.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Order());

        // Reading a task: own, or lead.assign; a customer-only task of someone else is hidden (404) from a plain rep.
        await JsonAsync(await rep.Client.GetAsync($"/api/tasks/{mine}"), HttpStatusCode.OK);
        await ProblemAsync(await rep.Client.GetAsync($"/api/tasks/{theirsCustomerOnly}"), HttpStatusCode.NotFound, NotFound);
        await JsonAsync(await manager.Client.GetAsync($"/api/tasks/{theirsCustomerOnly}"), HttpStatusCode.OK);
        // A rep at another rooftop never sees a lead task of rooftop A.
        await ProblemAsync(await repAtB.Client.GetAsync($"/api/tasks/{mine}"), HttpStatusCode.NotFound, NotFound);

        // Completing or cancelling someone else's task: lead.assign. A rep gets 403 on a lead task they can see, 404 on a hidden one.
        var etag = await TaskETagAsync(manager, theirs);
        await ProblemAsync(await rep.Client.SendAsync(Post($"/api/tasks/{theirs}/complete", new { }, etag)), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await rep.Client.SendAsync(Post($"/api/tasks/{theirs}/cancel", new { }, etag)), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await rep.Client.SendAsync(Post($"/api/tasks/{theirsCustomerOnly}/complete", new { }, etag)), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await repAtB.Client.SendAsync(Post($"/api/tasks/{theirs}/complete", new { }, etag)), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(TaskStatus.Open, await ReadAsync(tenantId, db => db.Set<CrmTask>().Where(t => t.Id == theirs).Select(t => t.Status).SingleAsync()));
        await JsonAsync(await manager.Client.SendAsync(Post($"/api/tasks/{theirs}/complete", new { }, etag)), HttpStatusCode.NoContent);
        await JsonAsync(await TaskActAsync(manager, theirsCustomerOnly, "cancel"), HttpStatusCode.NoContent);
        Assert.Equal(manager.UserId, await ReadAsync(tenantId, db => db.Set<Activity>().Where(x => x.Kind == ActivityKind.TaskCompleted && x.LeadId == leadId).Select(x => x.UserId).SingleAsync()));

        // Creating a task for someone else needs lead.assign and an eligible target; assigning needs lead.assign.
        await ProblemAsync(await rep.Client.PostAsJsonAsync("/api/tasks", new { title = "x", type = "Call", priority = "Low", leadId, assignedUserId = otherRep.UserId }),
            HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await manager.Client.PostAsJsonAsync("/api/tasks", new { title = "x", type = "Call", priority = "Low", leadId, assignedUserId = repAtB.UserId }),
            HttpStatusCode.BadRequest, ValidationFailed);
        var given = await CreateTaskAsync(manager, new { title = "For other", type = "Call", priority = "Low", leadId, assignedUserId = otherRep.UserId });
        Assert.Equal(otherRep.UserId, await ReadAsync(tenantId, db => db.Set<CrmTask>().Where(t => t.Id == given).Select(t => t.AssignedUserId).SingleAsync()));

        await ProblemAsync(await TaskActAsync(rep, mine, "assign", new { userId = otherRep.UserId }), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await manager.Client.SendAsync(Post($"/api/tasks/{given}/assign", new { userId = otherRep.UserId }, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await TaskActAsync(manager, given, "assign", new { }), HttpStatusCode.BadRequest, ValidationFailed);
        // Ineligible: holds lead.write only at the other rooftop (task is on a rooftop A lead), or is not a user at all.
        await ProblemAsync(await TaskActAsync(manager, given, "assign", new { userId = repAtB.UserId }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await TaskActAsync(manager, given, "assign", new { userId = Guid.NewGuid() }), HttpStatusCode.BadRequest, ValidationFailed);
        var assigned = await TaskActAsync(manager, given, "assign", new { userId = rep.UserId });
        await JsonAsync(assigned, HttpStatusCode.NoContent);
        Assert.NotNull(assigned.Headers.ETag);
        Assert.Equal(rep.UserId, await ReadAsync(tenantId, db => db.Set<CrmTask>().Where(t => t.Id == given).Select(t => t.AssignedUserId).SingleAsync()));
        // A task at a rooftop outside the manager's scope is 404.
        var taskAtB = await CreateTaskAsync(repAtB, new { title = "B", type = "Call", priority = "Low", leadId = leadAtB });
        await ProblemAsync(await manager.Client.SendAsync(Post($"/api/tasks/{taskAtB}/assign", new { userId = rep.UserId }, etag)), HttpStatusCode.NotFound, NotFound);
        // A customer-only task: the target must be eligible at some rooftop the manager may assign at.
        await JsonAsync(await TaskActAsync(manager, await CreateTaskAsync(manager, new { title = "C", type = "Call", priority = "Low", customerId }), "assign", new { userId = otherRep.UserId }),
            HttpStatusCode.NoContent);
        await ProblemAsync(await TaskActAsync(manager, await CreateTaskAsync(manager, new { title = "C2", type = "Call", priority = "Low", customerId }), "assign", new { userId = repAtB.UserId }),
            HttpStatusCode.BadRequest, ValidationFailed);
    }
}
