using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// CRM showroom Task 1 (design 6.5): who may call <c>POST /api/showroom/{rooftop}/up-queue/move</c> and what it refuses. A store outside the
/// caller's <c>lead.assign</c> stores is 404, never 403. What a move does to the queue is in <see cref="ShowroomTests"/>.
/// Task 2 (design 6.2, 6.3): the same for <c>GET …/open-visits</c> (<c>lead.read</c>), and what a store with no time zone answers. The stores
/// here have no time zone unless a test sets one.
/// </summary>
[Collection("platform")]
public sealed class ShowroomApiTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private static readonly string[] Manager = ["lead.read", "lead.write", "lead.assign"];
    private static readonly string[] Salesperson = ["lead.read", "lead.write"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    [Fact]
    public async Task Move_needs_lead_assign()
    {
        var s = await StoreAsync("ShowroomMovePermission");
        var salesperson = await SignInAsync(s.TenantId, Salesperson, s.A);
        var manager = await SignInAsync(s.TenantId, Manager, s.A);

        Assert.Equal(HttpStatusCode.Forbidden, (await MoveAsync(salesperson, s.A, new { userId = s.Second, direction = "up", passingUserId = s.First })).StatusCode);
        Assert.Equal([s.First, s.Second], await OrderAsync(s.TenantId, s.A));

        var moved = await MoveAsync(manager, s.A, new { userId = s.Second, direction = "up", passingUserId = s.First });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var answer = JsonDocument.Parse(await moved.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal([s.Second, s.First], answer.EnumerateArray().Select(i => i.GetProperty("userId").GetGuid()));
        Assert.Equal([s.Second, s.First], await OrderAsync(s.TenantId, s.A));
    }

    [Fact]
    public async Task Move_at_a_store_outside_scope_is_404()
    {
        var s = await StoreAsync("ShowroomMoveScope");
        // Works leads at A but assigns them only at B: the queue at A is not theirs to order.
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        await CrmTestData.GrantAsync(Sql, s.TenantId, user.UserId, Manager, s.B);
        var other = await StoreAsync("ShowroomMoveOtherDealer");

        foreach (var store in new[] { s.A, other.A, Guid.NewGuid() })
            await ProblemAsync(await MoveAsync(user, store, new { userId = s.Second, direction = "up", passingUserId = s.First }), HttpStatusCode.NotFound, "not-found",
                "The rooftop was not found.");
        Assert.Equal([s.First, s.Second], await OrderAsync(s.TenantId, s.A));
        Assert.Equal([other.First, other.Second], await OrderAsync(other.TenantId, other.A));
    }

    [Fact]
    public async Task Move_of_a_non_member_is_404()
    {
        var s = await StoreAsync("ShowroomMoveNonMember");
        var manager = await SignInAsync(s.TenantId, Manager, s.A);

        await ProblemAsync(await MoveAsync(manager, s.A, new { userId = manager.UserId, direction = "up", passingUserId = s.Second }), HttpStatusCode.NotFound, "not-found",
            "No such member of the up queue.");
        Assert.Equal([s.First, s.Second], await OrderAsync(s.TenantId, s.A));
    }

    [Fact]
    public async Task Move_with_a_bad_direction_no_user_no_neighbour_or_a_bad_body_is_400()
    {
        var s = await StoreAsync("ShowroomMoveInvalid");
        var manager = await SignInAsync(s.TenantId, Manager, s.A);

        // Exactly "up" or "down": a parsed enum would read "up,down" as Down and "1" as Down.
        foreach (var direction in new[] { null, "", "sideways", "Up", "up,down", "1" })
        {
            var problem = await ProblemAsync(await MoveAsync(manager, s.A, new { userId = s.First, direction, passingUserId = s.Second }), HttpStatusCode.BadRequest, "validation-failed");
            Assert.Equal("Must be up or down.", problem.GetProperty("errors").GetProperty("direction").GetString());
        }

        var noUser = await ProblemAsync(await MoveAsync(manager, s.A, new { direction = "down", passingUserId = s.Second }), HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal("Required.", noUser.GetProperty("errors").GetProperty("userId").GetString());
        var noNeighbour = await ProblemAsync(await MoveAsync(manager, s.A, new { userId = s.First, direction = "down" }), HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal("Required.", noNeighbour.GetProperty("errors").GetProperty("passingUserId").GetString());
        // Bodies the framework cannot read (Task 1 review, m3), and an empty object.
        foreach (var body in new[]
                 {
                     "", "null", "{}",
                     $$"""{ "userId": "x", "direction": "down", "passingUserId": "{{s.Second}}" }""",
                     $$"""{ "userId": "{{s.First}}", "direction": "down", "passingUserId": "x" }""",
                 })
        {
            using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            await ProblemAsync(await manager.Client.PostAsync($"/api/showroom/{s.A}/up-queue/move", content), HttpStatusCode.BadRequest, "validation-failed");
        }

        Assert.Equal([s.First, s.Second], await OrderAsync(s.TenantId, s.A));
        await using var db = TenantScope.Create(Sql, s.TenantId);
        Assert.False(await db.Set<OutboxMessage>().AnyAsync(m => m.RoutingKey == "crm.upqueue.changed"));
    }

    [Fact]
    public async Task Open_visits_need_lead_read()
    {
        var s = await StoreAsync("ShowroomOpenPermission");
        var reader = await SignInAsync(s.TenantId, ["lead.read"], s.A);
        var other = await SignInAsync(s.TenantId, ["customer.read"], s.A);

        Assert.Equal(HttpStatusCode.OK, (await reader.Client.GetAsync($"/api/showroom/{s.A}/open-visits")).StatusCode);
        await ProblemAsync(await other.Client.GetAsync($"/api/showroom/{s.A}/open-visits"), HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Open_visits_at_a_store_outside_scope_is_404()
    {
        var s = await StoreAsync("ShowroomOpenScope");
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        var other = await StoreAsync("ShowroomOpenOtherDealer");

        foreach (var store in new[] { s.B, other.A, Guid.NewGuid() })
            await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{store}/open-visits"), HttpStatusCode.NotFound, "not-found",
                "The rooftop was not found.");
    }

    /// <summary>Review Focus 2: a store with no time zone still sees who is in the showroom, from an earlier day too, and can end the visit.</summary>
    [Fact]
    public async Task Open_visits_answer_at_a_store_with_no_time_zone()
    {
        var s = await StoreAsync("ShowroomOpenNoZone");
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        var customer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Morgan", "Example");
        var visit = new ShowroomVisit
        {
            TenantId = s.TenantId, RooftopId = s.A, CustomerId = customer, SalespersonId = s.First, UpType = UpType.Fresh,
            ArrivedAt = _api.Time.GetUtcNow().UtcDateTime.AddHours(-50),
        };
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(visit);
            await db.SaveChangesAsync();
        }

        Assert.Equal([visit.Id], await OpenAsync());
        var ended = await user.Client.PostAsJsonAsync($"/api/showroom/visits/{visit.Id}/depart", new { outcome = "Will come back" });
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        Assert.Empty(await OpenAsync());

        async Task<List<Guid>> OpenAsync()
        {
            var response = await user.Client.GetAsync($"/api/showroom/{s.A}/open-visits");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            return [.. JsonDocument.Parse(body).RootElement.GetProperty("visits").EnumerateArray().Select(v => v.GetProperty("id").GetGuid())];
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Mars Standard Time")]
    public async Task Board_at_a_store_with_no_time_zone_is_no_time_zone_not_an_error(string? zone)
    {
        var s = await StoreAsync("ShowroomBoardNoZone");
        if (zone is not null)
        {
            await using var db = TenantScope.Create(Sql, s.TenantId);
            db.Add(new TenantSetting { TenantId = s.TenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = zone });
            await db.SaveChangesAsync();
        }

        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        foreach (var query in new[] { "", "?date=2026-12-23" })
        {
            var problem = await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{s.A}/board{query}"), HttpStatusCode.Conflict, "no-time-zone",
                "The store has no time zone.");
            Assert.Equal("The store's time zone is not set or is not a known one, so its day cannot be worked out.", problem.GetProperty("detail").GetString());
        }

        // The store and the date are judged first.
        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{s.B}/board"), HttpStatusCode.NotFound, "not-found");
        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{s.A}/board?date=yesterday"), HttpStatusCode.BadRequest, "validation-failed");
    }

    /// <summary>Return visits Task 1: the answer to a walk-in, the refusal of a second one (ids and a time only) and a key used elsewhere.</summary>
    [Fact]
    public async Task A_walk_in_answers_its_key_and_a_second_one_is_refused_with_ids_only()
    {
        var s = await StoreAsync("ShowroomWalkInKey");
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        await CrmTestData.GrantAsync(Sql, s.TenantId, user.UserId, Salesperson, s.B);
        await CrmTestData.GrantAsync(Sql, s.TenantId, s.First, Salesperson, s.A); // so that they can take the walk-in
        var customer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Morgan", "Example");
        var clientKey = Guid.NewGuid();
        Task<HttpResponseMessage> WalkIn(Guid rooftopId, Guid? key) =>
            user.Client.PostAsJsonAsync("/api/showroom/visits", new { rooftopId, customerId = customer, upType = "Fresh", clientKey = key });

        foreach (var replayed in new[] { false, true })
        {
            var response = await WalkIn(s.A, clientKey);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(["customerCreated", "customerId", "endedEarlierVisitId", "opportunityId", "replayed", "salespersonId", "visitId"],
                answer.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal(replayed, answer.GetProperty("replayed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, answer.GetProperty("endedEarlierVisitId").ValueKind);
        }

        // Without a key, or with a new one, it is a second walk-in.
        foreach (var key in new Guid?[] { null, Guid.NewGuid() })
        {
            var refused = await ProblemAsync(await WalkIn(s.A, key), HttpStatusCode.Conflict, "customer-already-in-showroom", "The customer is in the showroom already.");
            Assert.Empty(refused.EnumerateObject().Select(p => p.Name)
                .Except(["type", "title", "status", "detail", "instance", "traceId", "correlationId", "visitId", "arrivedAt", "salespersonId"]));
            Assert.Equal(s.First, refused.GetProperty("salespersonId").GetGuid());
            Assert.NotEqual(Guid.Empty, refused.GetProperty("visitId").GetGuid());
            Assert.EndsWith("Z", refused.GetProperty("arrivedAt").GetString());
            Assert.DoesNotContain("Morgan", refused.GetRawText(), StringComparison.Ordinal);
        }

        await ProblemAsync(await WalkIn(s.B, clientKey), HttpStatusCode.Conflict, "conflict");
        // A store outside the caller's scope is 404 whatever the key.
        var other = await StoreAsync("ShowroomWalkInKeyOther");
        await ProblemAsync(await WalkIn(other.A, clientKey), HttpStatusCode.NotFound, "not-found", "The rooftop was not found.");
    }

    [Fact]
    public async Task A_bad_client_key_is_400()
    {
        var s = await StoreAsync("ShowroomBadKey");
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        var customer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Morgan", "Example");
        Task<HttpResponseMessage> WalkIn(string clientKey) =>
            user.Client.PostAsJsonAsync("/api/showroom/visits", new { rooftopId = s.A, customerId = customer, upType = "Fresh", clientKey });

        foreach (var key in new[] { "", "x", "123" })
            await ProblemAsync(await WalkIn(key), HttpStatusCode.BadRequest, "validation-failed");
        // All zeros is what a client that forgot to make a key sends: every such client would share it.
        var zero = await ProblemAsync(await WalkIn(Guid.Empty.ToString()), HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal("Must not be all zeros.", zero.GetProperty("errors").GetProperty("clientKey").GetString());
        await using var db = TenantScope.Create(Sql, s.TenantId);
        Assert.False(await db.Set<ShowroomVisit>().AnyAsync());
    }

    /// <summary>Return visits Task 2: the answers of the two writes on a visit, whose permission they need, and where.</summary>
    [Fact]
    public async Task A_call_and_a_handover_answer_ids_only_within_the_callers_stores()
    {
        var s = await StoreAsync("ShowroomHandOver");
        await CrmTestData.GrantAsync(Sql, s.TenantId, s.First, Salesperson, s.A);
        await CrmTestData.GrantAsync(Sql, s.TenantId, s.Second, Salesperson, s.A);
        var user = await SignInAsync(s.TenantId, Salesperson, s.A);
        var customer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Morgan", "Example");
        var started = await user.Client.PostAsJsonAsync("/api/showroom/visits", new { rooftopId = s.A, customerId = customer, upType = "Fresh" });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var visit = JsonDocument.Parse(await started.Content.ReadAsStringAsync()).RootElement.GetProperty("visitId").GetGuid();
        Task<HttpResponseMessage> Call(SignedInUser by, Guid id) => by.Client.PostAsync(new Uri($"/api/showroom/visits/{id}/call", UriKind.Relative), null);
        Task<HttpResponseMessage> HandOver(SignedInUser by, Guid id, object body) => by.Client.PostAsJsonAsync($"/api/showroom/visits/{id}/handover", body);

        // lead.read is not enough; lead.write at another store, or in another dealership, sees no such visit.
        var reader = await SignInAsync(s.TenantId, ["lead.read"], s.A);
        await ProblemAsync(await Call(reader, visit), HttpStatusCode.Forbidden, "forbidden");
        await ProblemAsync(await HandOver(reader, visit, new { to = "next", expectedSalespersonId = s.First }), HttpStatusCode.Forbidden, "forbidden");
        var stranger = await StoreAsync("ShowroomHandOverOther");
        foreach (var outside in new[] { await SignInAsync(s.TenantId, Manager, s.B), await SignInAsync(stranger.TenantId, Manager, stranger.A) })
        {
            await ProblemAsync(await Call(outside, visit), HttpStatusCode.NotFound, "not-found", "The visit was not found.");
            foreach (var to in new[] { "next", "me" })
                await ProblemAsync(await HandOver(outside, visit, new { to, expectedSalespersonId = s.First }), HttpStatusCode.NotFound, "not-found", "The visit was not found.");
        }
        await ProblemAsync(await Call(user, Guid.NewGuid()), HttpStatusCode.NotFound, "not-found");
        await ProblemAsync(await HandOver(user, Guid.NewGuid(), new { to = "next" }), HttpStatusCode.NotFound, "not-found");

        foreach (var body in new object[] { new { expectedSalespersonId = s.First }, new { to = "Next", expectedSalespersonId = s.First }, new { to = "you", expectedSalespersonId = s.First } })
        {
            var bad = await ProblemAsync(await HandOver(user, visit, body), HttpStatusCode.BadRequest, "validation-failed");
            Assert.Equal("Must be next or me.", bad.GetProperty("errors").GetProperty("to").GetString());
        }
        await ProblemAsync(await HandOver(user, visit, new { to = "me", expectedSalespersonId = "x" }), HttpStatusCode.BadRequest, "validation-failed");

        foreach (var called in new[] { "true", "false" })
        {
            var answer = await Call(user, visit);
            Assert.Equal((HttpStatusCode.OK, $$"""{"called":{{called}}}"""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        }

        // A manager may hand over although the salesperson was told a moment ago, and so may anyone: when is the page's rule.
        var manager = await SignInAsync(s.TenantId, Manager, s.A);
        foreach (var (by, to, from, now) in new[] { (manager, "next", s.First, s.Second), (user, "me", s.Second, user.UserId) })
        {
            var answer = await HandOver(by, visit, new { to, expectedSalespersonId = from });
            Assert.Equal((HttpStatusCode.OK, $$"""{"salespersonId":"{{now}}"}"""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        }
        await ProblemAsync(await HandOver(manager, visit, new { to = "next" }), HttpStatusCode.Conflict, "conflict", "The visit changed.");
    }

    // ---- Helpers ----

    private sealed record Store(Guid TenantId, Guid A, Guid B, Guid First, Guid Second);

    /// <summary>A dealership with two stores and two Available salespeople in store A's queue.</summary>
    private async Task<Store> StoreAsync(string name)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, name);
        var first = await TestPeople.AddAsync(Sql, tenantId, $"riley.{Guid.NewGuid():N}@example.com", "Riley Example", UserStatus.Active);
        var second = await TestPeople.AddAsync(Sql, tenantId, $"avery.{Guid.NewGuid():N}@example.com", "Avery Fictional", UserStatus.Active);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new UpQueue { TenantId = tenantId, RooftopId = a, UserId = first, Position = 1, Status = UpQueueStatus.Available });
        db.Add(new UpQueue { TenantId = tenantId, RooftopId = a, UserId = second, Position = 2, Status = UpQueueStatus.Available });
        await db.SaveChangesAsync();
        return new Store(tenantId, a, b, first, second);
    }

    private async Task<SignedInUser> SignInAsync(Guid tenantId, string[] permissions, Guid rooftopId)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, rooftopId);
        return user;
    }

    private static Task<HttpResponseMessage> MoveAsync(SignedInUser user, Guid rooftopId, object body) =>
        user.Client.PostAsJsonAsync($"/api/showroom/{rooftopId}/up-queue/move", body);

    private async Task<List<Guid>> OrderAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<UpQueue>().AsNoTracking().Where(q => q.RooftopId == rooftopId).OrderBy(q => q.Position).Select(q => q.UserId).ToListAsync();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type, string? title = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal(ErrorBase + type, root.GetProperty("type").GetString());
        if (title is not null)
            Assert.Equal(title, root.GetProperty("title").GetString());
        return root;
    }
}
