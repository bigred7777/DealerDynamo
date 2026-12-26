using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Identity;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 14: the showroom walk-in log and the salesperson up queue.</summary>
[Collection("platform")]
public sealed class ShowroomTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string NoSalespersonAvailable = "https://dealer-platform/errors/no-salesperson-available";
    private const string VisitAlreadyEnded = "https://dealer-platform/errors/visit-already-ended";
    private const string Conflict = "https://dealer-platform/errors/conflict";
    private const string AlreadyHere = "https://dealer-platform/errors/customer-already-in-showroom";
    private const string EndedByReturn = "Ended when the customer came back.";
    private const string Eastern = "Eastern Standard Time";

    private static readonly string[] Desk = ["lead.read", "lead.write", "lead.assign"];
    private static readonly string[] Sales = ["lead.read", "lead.write"];
    private static readonly string[] ReadOnly = ["lead.read"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    /// <summary>A tenant (<paramref name="zone"/>; null: none set) with a signed-in user holding <paramref name="permissions"/> at rooftop A.</summary>
    private async Task<(SignedInUser User, Guid TenantId, Guid A, Guid B)> SetupAsync(string[]? permissions = null, string? zone = Eastern)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Showroom");
        if (zone is not null)
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = zone });
            await db.SaveChangesAsync();
        }

        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? Desk, a);
        return (user, tenantId, a, b);
    }

    private async Task<Guid> RepAsync(Guid tenantId, string[] permissions, params Guid[] rooftops)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(await TestPeople.NewAsync(Sql, tenantId, $"u{Guid.NewGuid():N}@example.test", "Rep " + id.ToString("N")[..6], UserStatus.Active, id));
            await db.SaveChangesAsync();
        }

        if (rooftops.Length > 0)
            await CrmTestData.GrantAsync(Sql, tenantId, id, permissions, rooftops);
        return id;
    }

    /// <summary>Queue rows at positions 1..n in the order given.</summary>
    private async Task SeedQueueAsync(Guid tenantId, Guid rooftopId, params (Guid UserId, UpQueueStatus Status)[] members)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        foreach (var ((userId, status), i) in members.Select((m, i) => (m, i)))
            db.Add(new UpQueue { TenantId = tenantId, RooftopId = rooftopId, UserId = userId, Position = i + 1, Status = status });
        await db.SaveChangesAsync();
    }

    private async Task<List<(Guid UserId, int Position, UpQueueStatus Status)>> QueueAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await db.Set<UpQueue>().AsNoTracking().Where(q => q.RooftopId == rooftopId).OrderBy(q => q.Position)
                .Select(q => new { q.UserId, q.Position, q.Status }).ToListAsync())
            .Select(q => (q.UserId, q.Position, q.Status)).ToList();
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private async Task<List<JsonElement>> OutboxAsync(Guid tenantId, string routingKey)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == routingKey).OrderBy(m => m.CreatedAt)
                .Select(m => m.PayloadJson).ToListAsync())
            .Select(p => JsonDocument.Parse(p).RootElement.Clone()).ToList();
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

    private static object NewCustomer(string? phone = null, string? email = null) =>
        new { firstName = "Walk", lastName = "In", phone, email = email ?? $"w{Guid.NewGuid():N}@x.example" };

    private static Task<HttpResponseMessage> WalkInAsync(
        SignedInUser user, Guid rooftopId, Guid? customerId = null, object? newCustomer = null, Guid? salespersonId = null,
        Guid? opportunityId = null, string upType = "Fresh", Guid? clientKey = null) =>
        user.Client.PostAsJsonAsync("/api/showroom/visits", new
        {
            rooftopId, customerId, newCustomer = customerId is null ? newCustomer ?? NewCustomer() : null, upType, salespersonId, opportunityId,
            clientKey,
        });

    private static async Task<(Guid VisitId, Guid CustomerId, Guid OpportunityId, Guid? SalespersonId)> WalkInOkAsync(
        SignedInUser user, Guid rooftopId, Guid? customerId = null, object? newCustomer = null, Guid? salespersonId = null, Guid? opportunityId = null)
    {
        var body = await JsonAsync(await WalkInAsync(user, rooftopId, customerId, newCustomer, salespersonId, opportunityId), HttpStatusCode.Created);
        var sp = body.GetProperty("salespersonId");
        return (body.GetProperty("visitId").GetGuid(), body.GetProperty("customerId").GetGuid(), body.GetProperty("opportunityId").GetGuid(),
            sp.ValueKind == JsonValueKind.Null ? null : sp.GetGuid());
    }

    private static Task<HttpResponseMessage> DepartAsync(SignedInUser user, Guid visitId, string outcome = "Test drive, will return") =>
        user.Client.PostAsJsonAsync($"/api/showroom/visits/{visitId}/depart", new { outcome });

    private async Task<Guid> OpportunityAsync(Guid tenantId, Guid rooftopId, Guid customerId, OpportunityStage stage)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var opp = new Opportunity
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, Stage = stage,
            ClosedAt = stage is OpportunityStage.Lost ? DateTime.UtcNow : null, LostReason = stage is OpportunityStage.Lost ? "gone" : null,
        };
        db.Add(opp);
        await db.SaveChangesAsync();
        return opp.Id;
    }

    // ---------------------------------------------------------------- brief tests

    [Fact]
    public async Task Walk_in_takes_next_available_and_rotates()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var first = await RepAsync(tenantId, Sales, a);
        var second = await RepAsync(tenantId, Sales, a);
        var away = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (first, UpQueueStatus.Available), (second, UpQueueStatus.Available), (away, UpQueueStatus.Away));

        var visit = await WalkInOkAsync(user, a);
        Assert.Equal(first, visit.SalespersonId);
        Assert.Equal(
            [(second, 1, UpQueueStatus.Available), (away, 2, UpQueueStatus.Away), (first, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));

        // The next walk-in skips the Away member.
        var next = await WalkInOkAsync(user, a);
        Assert.Equal(second, next.SalespersonId);
        Assert.Equal(
            [(away, 1, UpQueueStatus.Away), (first, 2, UpQueueStatus.WithCustomer), (second, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));

        // Visit row, Visit activity, new opportunity at Showed owned by the salesperson.
        var row = await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().AsNoTracking().SingleAsync(v => v.Id == visit.VisitId));
        Assert.Equal((a, visit.CustomerId, visit.OpportunityId, first, UpType.Fresh, (DateTime?)null),
            (row.RooftopId, row.CustomerId, row.OpportunityId!.Value, row.SalespersonId!.Value, row.UpType, row.DepartedAt));
        var activity = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(x => x.CustomerId == visit.CustomerId));
        Assert.Equal((ActivityKind.Visit, visit.OpportunityId, first), (activity.Kind, activity.OpportunityId!.Value, activity.UserId!.Value));
        var opp = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == visit.OpportunityId));
        Assert.Equal((OpportunityStage.Showed, first, visit.CustomerId), (opp.Stage, opp.SalespersonId!.Value, opp.CustomerId));

        // Events: ids only.
        var started = await OutboxAsync(tenantId, "crm.showroom.visit_started");
        Assert.Equal(2, started.Count);
        Assert.Equal(visit.VisitId, started[0].GetProperty("visitId").GetGuid());
        Assert.Equal(a, started[0].GetProperty("rooftopId").GetGuid());
        Assert.Equal(first, started[0].GetProperty("salespersonId").GetGuid());
        Assert.Equal(["actorUserId", "rooftopId", "salespersonId", "visitId"], started[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var changed = await OutboxAsync(tenantId, "crm.upqueue.changed");
        Assert.Equal(2, changed.Count);
        Assert.All(changed, c => Assert.Equal(a, c.GetProperty("rooftopId").GetGuid()));

        // The queue as the API shows it.
        var queue = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK);
        var items = queue.EnumerateArray().ToList();
        Assert.Equal([away, first, second], items.Select(i => i.GetProperty("userId").GetGuid()));
        Assert.Equal([1, 2, 3], items.Select(i => i.GetProperty("position").GetInt32()));
        Assert.Equal(["Away", "WithCustomer", "WithCustomer"], items.Select(i => i.GetProperty("status").GetString()));
        Assert.StartsWith("Rep ", items[0].GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task No_one_available_409()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var busy = await RepAsync(tenantId, Sales, a);
        var away = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (busy, UpQueueStatus.WithCustomer), (away, UpQueueStatus.Away));
        var email = $"n{Guid.NewGuid():N}@x.example";

        const string detail = "Nobody in the up queue is available and able to take customers.";
        var refused = await ProblemAsync(await WalkInAsync(user, a, newCustomer: NewCustomer(email: email)), HttpStatusCode.Conflict, NoSalespersonAvailable);
        Assert.Equal(detail, refused.GetProperty("detail").GetString());

        // Nothing was written: no customer, visit, opportunity or event; the queue is unchanged.
        Assert.False(await ReadAsync(tenantId, db => db.Set<CustomerEmail>().AnyAsync(e => e.Address == email)));
        Assert.False(await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().AnyAsync()));
        Assert.False(await ReadAsync(tenantId, db => db.Set<Opportunity>().AnyAsync()));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));
        Assert.Equal([(busy, 1, UpQueueStatus.WithCustomer), (away, 2, UpQueueStatus.Away)], await QueueAsync(tenantId, a));

        // An empty queue is the same answer, and its words are true of it too.
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<UpQueue>().ExecuteDeleteAsync();
        refused = await ProblemAsync(await WalkInAsync(user, a), HttpStatusCode.Conflict, NoSalespersonAvailable);
        Assert.Equal(detail, refused.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Depart_returns_salesperson()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        var other = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.Available), (other, UpQueueStatus.Available));
        var visit = await WalkInOkAsync(user, a);
        Assert.Equal(rep, visit.SalespersonId);
        _api.Time.Advance(TimeSpan.FromMinutes(40));

        await JsonAsync(await DepartAsync(user, visit.VisitId), HttpStatusCode.OK);

        // Available again, keeping the position taken at pickup.
        Assert.Equal([(other, 1, UpQueueStatus.Available), (rep, 2, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        var row = await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().AsNoTracking().SingleAsync(v => v.Id == visit.VisitId));
        Assert.NotNull(row.DepartedAt);
        Assert.True(row.DepartedAt >= row.ArrivedAt.AddMinutes(39));
        Assert.Equal("Test drive, will return", row.Outcome);
        var ended = Assert.Single(await OutboxAsync(tenantId, "crm.showroom.visit_ended"));
        Assert.Equal((visit.VisitId, a, rep),
            (ended.GetProperty("visitId").GetGuid(), ended.GetProperty("rooftopId").GetGuid(), ended.GetProperty("salespersonId").GetGuid()));
        Assert.Equal(2, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count);

        // A second depart of the same visit.
        await ProblemAsync(await DepartAsync(user, visit.VisitId), HttpStatusCode.Conflict, VisitAlreadyEnded);
        await ProblemAsync(await DepartAsync(user, Guid.NewGuid()), HttpStatusCode.NotFound, NotFound);
        Assert.Single(await OutboxAsync(tenantId, "crm.showroom.visit_ended"));
    }

    [Fact]
    public async Task Reorder_requires_exact_member_set()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        var x = await RepAsync(tenantId, Sales, a);
        var y = await RepAsync(tenantId, Sales, a);
        var z = await RepAsync(tenantId, Sales, a);
        var outsider = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (x, UpQueueStatus.Available), (y, UpQueueStatus.WithCustomer), (z, UpQueueStatus.Away));
        Task<HttpResponseMessage> Reorder(params Guid[] ids) => user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/reorder", new { userIds = ids });

        await ProblemAsync(await Reorder(z, y), HttpStatusCode.BadRequest, ValidationFailed);              // missing
        await ProblemAsync(await Reorder(z, y, x, outsider), HttpStatusCode.BadRequest, ValidationFailed); // extra
        await ProblemAsync(await Reorder(z, y, x, x), HttpStatusCode.BadRequest, ValidationFailed);        // duplicate
        await ProblemAsync(await Reorder(z, y, y), HttpStatusCode.BadRequest, ValidationFailed);           // duplicate, same count
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/reorder", new { }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal([(x, 1, UpQueueStatus.Available), (y, 2, UpQueueStatus.WithCustomer), (z, 3, UpQueueStatus.Away)], await QueueAsync(tenantId, a));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));

        var ok = await JsonAsync(await Reorder(z, x, y), HttpStatusCode.OK);
        Assert.Equal([z, x, y], ok.EnumerateArray().Select(i => i.GetProperty("userId").GetGuid()));
        // Statuses are kept; positions follow the list.
        Assert.Equal([(z, 1, UpQueueStatus.Away), (x, 2, UpQueueStatus.Available), (y, 3, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));

        // Another rooftop is out of scope (404), and reorder needs lead.assign.
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/showroom/{b}/up-queue/reorder", new { userIds = Array.Empty<Guid>() }), HttpStatusCode.NotFound, NotFound);
        var (rep, repTenant, repRooftop, _) = await SetupAsync(Sales);
        await SeedQueueAsync(repTenant, repRooftop, (rep.UserId, UpQueueStatus.Available));
        var forbidden = await rep.Client.PostAsJsonAsync($"/api/showroom/{repRooftop}/up-queue/reorder", new { userIds = new[] { rep.UserId } });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Concurrent_walk_ins_get_different_salespeople()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        const int members = 4;
        var reps = new List<Guid>();
        for (var i = 0; i < members; i++)
            reps.Add(await RepAsync(tenantId, Sales, a));
        await SeedQueueAsync(tenantId, a, [.. reps.Select(r => (r, UpQueueStatus.Available))]);

        // All walk-ins at once, each on its own request (and so its own context, connection and transaction).
        using var gate = new SemaphoreSlim(0);
        var calls = Enumerable.Range(0, members).Select(async _ =>
        {
            await gate.WaitAsync();
            return await WalkInAsync(user, a);
        }).ToList();
        gate.Release(members);
        var responses = await Task.WhenAll(calls);

        var picked = new List<Guid>();
        foreach (var response in responses)
            picked.Add((await JsonAsync(response, HttpStatusCode.Created)).GetProperty("salespersonId").GetGuid());
        Assert.Equal(reps.Order(), picked.Order());

        var queue = await QueueAsync(tenantId, a);
        Assert.Equal(Enumerable.Range(1, members), queue.Select(q => q.Position));
        Assert.All(queue, q => Assert.Equal(UpQueueStatus.WithCustomer, q.Status));
        Assert.Equal(members, await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().CountAsync()));

        // One more: nobody is left.
        await ProblemAsync(await WalkInAsync(user, a), HttpStatusCode.Conflict, NoSalespersonAvailable);
    }

    [Fact]
    public async Task Board_uses_rooftop_local_day()
    {
        // Pin the host clock to 03:00Z two days ahead: in New York that is 22:00 (EST) or 23:00 (EDT) the evening BEFORE, so the UTC
        // date and the rooftop-local date differ. Pinned before sign-in, so the session is issued on the pinned clock.
        var pinnedUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(3), DateTimeKind.Utc);
        _api.Time.Advance(pinnedUtc - _api.Time.GetUtcNow().UtcDateTime);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(pinnedUtc, zone));
        Assert.NotEqual(DateOnly.FromDateTime(pinnedUtc), localToday);

        var (user, tenantId, a, b) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Bo", "Ard", [$"b{Guid.NewGuid():N}@x.example"]);
        var rep = await RepAsync(tenantId, Sales, a);
        // 2026-11-10 in New York (EST, UTC-5) is [05:00Z on the 10th, 05:00Z on the 11th).
        var times = new[]
        {
            new DateTime(2026, 11, 10, 4, 30, 0, DateTimeKind.Utc),  // 23:30 on the 9th, local
            new DateTime(2026, 11, 10, 5, 30, 0, DateTimeKind.Utc),  // 00:30 on the 10th
            new DateTime(2026, 11, 11, 4, 30, 0, DateTimeKind.Utc),  // 23:30 on the 10th
            new DateTime(2026, 11, 11, 5, 30, 0, DateTimeKind.Utc),  // 00:30 on the 11th
            pinnedUtc.AddHours(-1),                                  // local today (evening); same UTC date as "now"
            pinnedUtc.AddHours(3),                                   // same UTC date as "now", but local TOMORROW (01:00 or 02:00)
            pinnedUtc.AddHours(-12),                                 // local today (morning); the PREVIOUS UTC date
        };
        var ids = new List<Guid>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var t in times)
            {
                var v = new ShowroomVisit { TenantId = tenantId, RooftopId = a, CustomerId = customer, ArrivedAt = t, SalespersonId = rep, UpType = UpType.BeBack };
                db.Add(v);
                ids.Add(v.Id);
            }

            // Same local day at another rooftop: never on A's board.
            db.Add(new ShowroomVisit { TenantId = tenantId, RooftopId = b, CustomerId = customer, ArrivedAt = times[1].AddHours(1), UpType = UpType.Fresh });
            db.Add(new ShowroomVisit { TenantId = tenantId, RooftopId = b, CustomerId = customer, ArrivedAt = pinnedUtc.AddHours(-2), UpType = UpType.Fresh });
            await db.SaveChangesAsync();
        }

        var board = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/board?date=2026-11-10"), HttpStatusCode.OK);
        var items = board.EnumerateArray().ToList();
        Assert.Equal([ids[2], ids[1]], items.Select(i => i.GetProperty("id").GetGuid())); // newest first
        Assert.Equal(customer, items[0].GetProperty("customerId").GetGuid());
        Assert.Equal(rep, items[0].GetProperty("salespersonId").GetGuid());
        Assert.Equal("BeBack", items[0].GetProperty("upType").GetString());

        // No date: today in the rooftop's zone, bucketed by the local day (a UTC-day board would show ids[5] and miss ids[6]).
        var today = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/board"), HttpStatusCode.OK);
        Assert.Equal([ids[4], ids[6]], today.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var explicitToday = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/board?date={localToday:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.Equal([ids[4], ids[6]], explicitToday.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));

        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{a}/board?date=10-11-2026x"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{b}/board?date=2026-11-10"), HttpStatusCode.NotFound, NotFound);
        // Dates whose day range cannot be computed are refused, not a 500 (M4).
        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{a}/board?date=9999-12-31"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync($"/api/showroom/{a}/board?date=0001-01-01"), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Visit_moves_opportunity_to_showed_not_backwards()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        var reps = new List<Guid>();
        for (var i = 0; i < 4; i++)
            reps.Add(await RepAsync(tenantId, Sales, a));
        await SeedQueueAsync(tenantId, a, [.. reps.Select(r => (r, UpQueueStatus.Available))]);

        // Earlier stage → Showed, with a status_changed event.
        var early = await CrmTestData.CustomerAsync(Sql, tenantId, "Ea", "Rly", [$"e{Guid.NewGuid():N}@x.example"]);
        var earlyOpp = await OpportunityAsync(tenantId, a, early, OpportunityStage.AppointmentSet);
        var v1 = await WalkInOkAsync(user, a, customerId: early);
        Assert.Equal(earlyOpp, v1.OpportunityId);
        Assert.Equal(OpportunityStage.Showed, await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == earlyOpp).Select(o => o.Stage).SingleAsync()));
        var changed = Assert.Single(await OutboxAsync(tenantId, "crm.opportunity.status_changed"));
        Assert.Equal(("AppointmentSet", "Showed"), (changed.GetProperty("from").GetString(), changed.GetProperty("to").GetString()));

        // Later stage stays put, and the visit links to it.
        var late = await CrmTestData.CustomerAsync(Sql, tenantId, "La", "Te", [$"l{Guid.NewGuid():N}@x.example"]);
        var lateOpp = await OpportunityAsync(tenantId, a, late, OpportunityStage.Demo);
        var v2 = await WalkInOkAsync(user, a, customerId: late);
        Assert.Equal(lateOpp, v2.OpportunityId);
        Assert.Equal(OpportunityStage.Demo, await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == lateOpp).Select(o => o.Stage).SingleAsync()));
        Assert.Single(await OutboxAsync(tenantId, "crm.opportunity.status_changed"));

        // A closed opportunity, or an open one at another rooftop, is not reused: a new one at Showed.
        var closed = await CrmTestData.CustomerAsync(Sql, tenantId, "Cl", "Osed", [$"c{Guid.NewGuid():N}@x.example"]);
        var lostOpp = await OpportunityAsync(tenantId, a, closed, OpportunityStage.Lost);
        var elsewhere = await OpportunityAsync(tenantId, b, closed, OpportunityStage.New);
        var v3 = await WalkInOkAsync(user, a, customerId: closed);
        Assert.NotEqual(lostOpp, v3.OpportunityId);
        Assert.NotEqual(elsewhere, v3.OpportunityId);
        var created = await ReadAsync(tenantId, db => db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.Id == v3.OpportunityId));
        Assert.Equal((OpportunityStage.Showed, a, closed), (created.Stage, created.RooftopId, created.CustomerId));
        Assert.Equal(OpportunityStage.New, await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == elsewhere).Select(o => o.Stage).SingleAsync()));

        // An explicit opportunity must be an open one of this customer at this rooftop (400 before anything changes).
        var queueBefore = await QueueAsync(tenantId, a);
        await ProblemAsync(await WalkInAsync(user, a, customerId: closed, opportunityId: lostOpp), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await WalkInAsync(user, a, customerId: closed, opportunityId: earlyOpp), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal(queueBefore, await QueueAsync(tenantId, a));
        await JsonAsync(await DepartAsync(user, v1.VisitId), HttpStatusCode.OK); // a second open visit on one day is refused
        var v4 = await WalkInOkAsync(user, a, customerId: early, opportunityId: earlyOpp);
        Assert.Equal(earlyOpp, v4.OpportunityId);
    }

    // ---------------------------------------------------------------- rulings

    [Fact]
    public async Task Walk_in_new_customer_reuses_phone_or_email_match()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.Available));
        var existing = await CrmTestData.CustomerAsync(Sql, tenantId, "Jo", "Smith", phones: ["+15551234567"]);

        var visit = await WalkInOkAsync(user, a, newCustomer: new { firstName = "Jo", lastName = "Smith", phone = "(555) 123-4567", email = (string?)null });

        Assert.Equal(existing, visit.CustomerId);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));

        // Validation: exactly one of customerId / newCustomer, a name, a valid upType, a valid phone.
        var body = new { rooftopId = a, customerId = existing, newCustomer = NewCustomer(), upType = "Fresh" };
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/showroom/visits", body), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/showroom/visits", new { rooftopId = a, upType = "Fresh" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await WalkInAsync(user, a, newCustomer: new { firstName = "", lastName = " ", phone = "+15551234567" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await WalkInAsync(user, a, newCustomer: NewCustomer(phone: "not a phone")), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await WalkInAsync(user, a, customerId: existing, upType: "Sideways"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await WalkInAsync(user, a, customerId: Guid.NewGuid()), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Explicit_member_salesperson_takes_the_up_and_rotates()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var first = await RepAsync(tenantId, Sales, a);
        var chosen = await RepAsync(tenantId, Sales, a);
        var last = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (first, UpQueueStatus.Available), (chosen, UpQueueStatus.Available), (last, UpQueueStatus.Available));

        var visit = await WalkInOkAsync(user, a, salespersonId: chosen);

        Assert.Equal(chosen, visit.SalespersonId);
        Assert.Equal(
            [(first, 1, UpQueueStatus.Available), (last, 2, UpQueueStatus.Available), (chosen, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));
    }

    [Fact]
    public async Task Explicit_non_member_salesperson_leaves_queue_untouched()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var member = await RepAsync(tenantId, Sales, a);
        var nonMember = await RepAsync(tenantId, Sales, a);
        // Even with nobody available, an explicit salesperson is not a 409.
        await SeedQueueAsync(tenantId, a, (member, UpQueueStatus.WithCustomer));

        var visit = await WalkInOkAsync(user, a, salespersonId: nonMember);

        Assert.Equal(nonMember, visit.SalespersonId);
        Assert.Equal([(member, 1, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));
        Assert.Single(await OutboxAsync(tenantId, "crm.showroom.visit_started"));

        // Their depart leaves the queue alone too.
        await JsonAsync(await DepartAsync(user, visit.VisitId), HttpStatusCode.OK);
        Assert.Equal([(member, 1, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));
    }

    [Fact]
    public async Task Explicit_salesperson_without_lead_write_at_rooftop_is_400()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        var readOnly = await RepAsync(tenantId, ReadOnly, a);
        var elsewhere = await RepAsync(tenantId, Sales, b);
        var member = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (member, UpQueueStatus.Available), (readOnly, UpQueueStatus.Available));

        foreach (var sp in new[] { readOnly, elsewhere, Guid.NewGuid() })
        {
            var problem = await ProblemAsync(await WalkInAsync(user, a, salespersonId: sp), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("salespersonId", out _));
        }

        Assert.Equal([(member, 1, UpQueueStatus.Available), (readOnly, 2, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        Assert.False(await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().AnyAsync()));
    }

    [Fact]
    public async Task Depart_leaves_queue_alone_when_away_left_or_with_another_customer()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var away = await RepAsync(tenantId, Sales, a);
        var leaver = await RepAsync(tenantId, Sales, a);
        var busy = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (away, UpQueueStatus.Available), (leaver, UpQueueStatus.Available), (busy, UpQueueStatus.Available));
        var awayVisit = await WalkInOkAsync(user, a);
        var leaverVisit = await WalkInOkAsync(user, a);
        var busyVisit1 = await WalkInOkAsync(user, a);
        Assert.Equal([away, leaver, busy], new[] { awayVisit.SalespersonId!.Value, leaverVisit.SalespersonId!.Value, busyVisit1.SalespersonId!.Value });
        // busy takes a second customer explicitly; away goes Away; leaver leaves the queue.
        var busyVisit2 = await WalkInOkAsync(user, a, salespersonId: busy);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await db.Set<UpQueue>().Where(q => q.UserId == away).ExecuteUpdateAsync(u => u.SetProperty(q => q.Status, UpQueueStatus.Away));
            await db.Set<UpQueue>().Where(q => q.UserId == leaver).ExecuteUpdateAsync(u => u.SetProperty(q => q.IsDeleted, true));
            await db.Set<UpQueue>().Where(q => q.UserId == busy).ExecuteUpdateAsync(u => u.SetProperty(q => q.Position, 2));
        }

        var before = await QueueAsync(tenantId, a);
        Assert.Equal([(away, 1, UpQueueStatus.Away), (busy, 2, UpQueueStatus.WithCustomer)], before);
        var changes = (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count;

        await JsonAsync(await DepartAsync(user, awayVisit.VisitId), HttpStatusCode.OK);
        await JsonAsync(await DepartAsync(user, leaverVisit.VisitId), HttpStatusCode.OK);
        await JsonAsync(await DepartAsync(user, busyVisit1.VisitId), HttpStatusCode.OK);
        Assert.Equal(before, await QueueAsync(tenantId, a));
        Assert.Equal(changes, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count);

        // busy's last open visit ends: Available, same position.
        await JsonAsync(await DepartAsync(user, busyVisit2.VisitId), HttpStatusCode.OK);
        Assert.Equal([(away, 1, UpQueueStatus.Away), (busy, 2, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        Assert.Equal(4, (await OutboxAsync(tenantId, "crm.showroom.visit_ended")).Count);
    }

    [Fact]
    public async Task Join_leave_away_back_and_rejoin()
    {
        var (user, tenantId, a, b) = await SetupAsync(Sales);
        var other1 = await RepAsync(tenantId, Sales, a);
        var other2 = await RepAsync(tenantId, Sales, a);
        Task<HttpResponseMessage> Act(string action, Guid? rooftop = null) =>
            user.Client.PostAsJsonAsync($"/api/showroom/{rooftop ?? a}/up-queue/{action}", new { });

        var joined = await JsonAsync(await Act("join"), HttpStatusCode.OK);
        Assert.Equal(user.UserId, Assert.Single(joined.EnumerateArray()).GetProperty("userId").GetGuid());
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new UpQueue { TenantId = tenantId, RooftopId = a, UserId = other1, Position = 2, Status = UpQueueStatus.Available });
            db.Add(new UpQueue { TenantId = tenantId, RooftopId = a, UserId = other2, Position = 3, Status = UpQueueStatus.Available });
            await db.SaveChangesAsync();
        }

        // Joining twice is a conflict; joining a rooftop outside scope is 404.
        Assert.Equal(HttpStatusCode.Conflict, (await Act("join")).StatusCode);
        await ProblemAsync(await Act("join", b), HttpStatusCode.NotFound, NotFound);

        await JsonAsync(await Act("away"), HttpStatusCode.OK);
        Assert.Equal((user.UserId, 1, UpQueueStatus.Away), (await QueueAsync(tenantId, a))[0]);
        await JsonAsync(await Act("back"), HttpStatusCode.OK);
        Assert.Equal((user.UserId, 1, UpQueueStatus.Available), (await QueueAsync(tenantId, a))[0]);

        // Leave compacts positions.
        await JsonAsync(await Act("leave"), HttpStatusCode.OK);
        Assert.Equal([(other1, 1, UpQueueStatus.Available), (other2, 2, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        Assert.Equal(HttpStatusCode.Conflict, (await Act("leave")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Act("away")).StatusCode);

        // Re-joining after leaving: at the bottom, Available (the soft-deleted row stays, filtered out of the unique index).
        await JsonAsync(await Act("join"), HttpStatusCode.OK);
        Assert.Equal(
            [(other1, 1, UpQueueStatus.Available), (other2, 2, UpQueueStatus.Available), (user.UserId, 3, UpQueueStatus.Available)],
            await QueueAsync(tenantId, a));
        Assert.Equal(2, await ReadAsync(tenantId, db => db.Set<UpQueue>().IgnoreQueryFilters().CountAsync(q => q.UserId == user.UserId)));
        Assert.Equal(5, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count); // join, away, back, leave, join
    }

    [Fact]
    public async Task Join_needs_lead_write_and_reads_need_lead_read()
    {
        var (reader, tenantId, a, b) = await SetupAsync(ReadOnly);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/join", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsJsonAsync("/api/showroom/visits", new { rooftopId = a })).StatusCode);
        await JsonAsync(await reader.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK);
        await ProblemAsync(await reader.Client.GetAsync($"/api/showroom/{b}/up-queue"), HttpStatusCode.NotFound, NotFound);
        Assert.Empty(await QueueAsync(tenantId, a));
    }

    // ---------------------------------------------------------------- fix round 1

    [Fact]
    public async Task Walk_in_skips_ineligible_available_members()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var disabled = await RepAsync(tenantId, Sales, a);
        var revoked = await RepAsync(tenantId, ReadOnly, a); // still in the queue, no longer holds lead.write here
        var eligible = await RepAsync(tenantId, Sales, a);
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<User>().Where(u => u.Id == disabled).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, UserStatus.Disabled));
        await SeedQueueAsync(tenantId, a, (disabled, UpQueueStatus.Available), (revoked, UpQueueStatus.Available), (eligible, UpQueueStatus.Available));

        var visit = await WalkInOkAsync(user, a);

        Assert.Equal(eligible, visit.SalespersonId);
        // Skipped members' rows are left as they are.
        Assert.Equal(
            [(disabled, 1, UpQueueStatus.Available), (revoked, 2, UpQueueStatus.Available), (eligible, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));
        // Nobody eligible left: 409, nothing written.
        await ProblemAsync(await WalkInAsync(user, a), HttpStatusCode.Conflict, NoSalespersonAvailable);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().CountAsync()));
    }

    [Fact]
    public async Task Manager_removes_member_and_positions_compact()
    {
        var (manager, tenantId, a, b) = await SetupAsync();
        var x = await RepAsync(tenantId, Sales, a);
        var y = await RepAsync(tenantId, Sales, a);
        var z = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (x, UpQueueStatus.Available), (y, UpQueueStatus.Away), (z, UpQueueStatus.WithCustomer));

        var left = await JsonAsync(await manager.Client.DeleteAsync($"/api/showroom/{a}/up-queue/{x}"), HttpStatusCode.OK);
        Assert.Equal([y, z], left.EnumerateArray().Select(i => i.GetProperty("userId").GetGuid()));
        Assert.Equal([(y, 1, UpQueueStatus.Away), (z, 2, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));

        // A non-member, or a rooftop outside scope: 404, and nothing changes.
        await ProblemAsync(await manager.Client.DeleteAsync($"/api/showroom/{a}/up-queue/{x}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await manager.Client.DeleteAsync($"/api/showroom/{b}/up-queue/{y}"), HttpStatusCode.NotFound, NotFound);
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));

        // A salesperson (no lead.assign) cannot remove anyone.
        var (rep, repTenant, repRooftop, _) = await SetupAsync(Sales);
        var other = await RepAsync(repTenant, Sales, repRooftop);
        await SeedQueueAsync(repTenant, repRooftop, (other, UpQueueStatus.Available));
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.Client.DeleteAsync($"/api/showroom/{repRooftop}/up-queue/{other}")).StatusCode);
        Assert.Equal([(other, 1, UpQueueStatus.Available)], await QueueAsync(repTenant, repRooftop));
    }

    [Fact]
    public async Task Depart_of_visit_at_out_of_scope_rooftop_is_404()
    {
        var (user, tenantId, _, b) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Ou", "Tside", [$"o{Guid.NewGuid():N}@x.example"]);
        Guid visitId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var v = new ShowroomVisit { TenantId = tenantId, RooftopId = b, CustomerId = customer, ArrivedAt = DateTime.UtcNow.AddMinutes(-10), UpType = UpType.Fresh };
            db.Add(v);
            await db.SaveChangesAsync();
            visitId = v.Id;
        }

        await ProblemAsync(await DepartAsync(user, visitId), HttpStatusCode.NotFound, NotFound);

        Assert.Null(await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().Where(v => v.Id == visitId).Select(v => v.DepartedAt).SingleAsync()));
        Assert.Empty(await OutboxAsync(tenantId, "crm.showroom.visit_ended"));
    }

    [Fact]
    public async Task Join_while_on_open_visit_is_with_customer()
    {
        var (user, tenantId, a, _) = await SetupAsync(Sales);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Op", "En", [$"v{Guid.NewGuid():N}@x.example"]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new ShowroomVisit
            {
                TenantId = tenantId, RooftopId = a, CustomerId = customer, ArrivedAt = DateTime.UtcNow.AddMinutes(-10), SalespersonId = user.UserId,
                UpType = UpType.Appointment,
            });
            await db.SaveChangesAsync();
        }

        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/join", new { }), HttpStatusCode.OK);

        Assert.Equal([(user.UserId, 1, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
    }

    [Fact]
    public async Task Queue_lock_covers_the_rooftop_range_not_the_tenant()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        var c = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new Rooftop { Id = c, TenantId = tenantId, Name = "Third", DealerCode = "D-" + c.ToString("N")[..8] });
            await db.SaveChangesAsync();
        }

        // The rooftops in index (uniqueidentifier) order. A HOLDLOCK range scan also locks the first key after its range, which is the
        // next rooftop's; the first and the third never touch.
        List<Guid> ordered;
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
            ordered = (await Db.QueryAsync(conn, "SELECT Id FROM platform.Rooftop WHERE TenantId = @t ORDER BY Id", ("@t", tenantId)))
                .Select(r => (Guid)r[0]!).ToList();
        Assert.Equal(new[] { a, b, c }.Order(), ordered.Order());
        var (first, third) = (ordered[0], ordered[2]);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Desk, b, c);
        var reps = new Dictionary<Guid, Guid>();
        foreach (var rooftop in ordered)
        {
            reps[rooftop] = await RepAsync(tenantId, Sales, rooftop);
            await SeedQueueAsync(tenantId, rooftop, (reps[rooftop], UpQueueStatus.Available));
        }

        // Another transaction holds the first rooftop's queue lock.
        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        await Showroom.UpQueueService.LockAsync(holder, first, CancellationToken.None);

        // A walk-in at the third rooftop is not blocked by it (before fix round 1 the lock covered the whole tenant's queue)...
        var otherTask = WalkInAsync(user, third);
        Assert.Same(otherTask, await Task.WhenAny(otherTask, Task.Delay(TimeSpan.FromSeconds(15))));
        Assert.Equal(reps[third], (await JsonAsync(await otherTask, HttpStatusCode.Created)).GetProperty("salespersonId").GetGuid());

        // ...while one at the locked rooftop waits for it.
        var sameTask = WalkInAsync(user, first);
        Assert.NotSame(sameTask, await Task.WhenAny(sameTask, Task.Delay(TimeSpan.FromSeconds(2))));
        await tx.RollbackAsync();
        Assert.Equal(reps[first], (await JsonAsync(await sameTask, HttpStatusCode.Created)).GetProperty("salespersonId").GetGuid());
    }

    [Fact]
    public async Task Impersonating_operator_cannot_change_the_queue()
    {
        var (_, tenantId, a, _) = await SetupAsync();
        var op = await OperatorClientAsync();
        HttpRequestMessage As(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path) { Content = method == HttpMethod.Get ? null : JsonContent.Create(new { }) };
            request.Headers.Add("X-Impersonate-Tenant", tenantId.ToString());
            return request;
        }

        // Support reads work; the impersonated request has no tenant User (UserId is null), and writes are refused cleanly.
        await JsonAsync(await op.SendAsync(As(HttpMethod.Get, $"/api/showroom/{a}/up-queue")), HttpStatusCode.OK);
        foreach (var action in new[] { "join", "leave", "away", "back" })
            Assert.Equal(HttpStatusCode.Forbidden, (await op.SendAsync(As(HttpMethod.Post, $"/api/showroom/{a}/up-queue/{action}"))).StatusCode);
        var move = As(HttpMethod.Post, $"/api/showroom/{a}/up-queue/move");
        move.Content = JsonContent.Create(new { userId = Guid.NewGuid(), direction = "up", passingUserId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Forbidden, (await op.SendAsync(move)).StatusCode);
        Assert.Empty(await QueueAsync(tenantId, a));
    }

    /// <summary>A platform operator account (as the migrator creates it) with an enrolled authenticator and a full session.</summary>
    private async Task<HttpClient> OperatorClientAsync()
    {
        var email = TestSignIn.NewEmail();
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var account = new IdentityAccount { UserName = email, Email = email, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow };
            Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().CreateAsync(account, TestSignIn.Password)).Succeeded);
        }

        var client = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(client, email, TestSignIn.Password)).MfaEnrollmentRequired);
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()));
        await TestSignIn.RefreshAntiforgeryAsync(client);
        return client;
    }

    // ---------------------------------------------------------------- CRM showroom Task 1: move one person, who can take customers

    private static Task<HttpResponseMessage> MoveAsync(SignedInUser user, Guid rooftopId, Guid userId, string direction, Guid passingUserId) =>
        user.Client.PostAsJsonAsync($"/api/showroom/{rooftopId}/up-queue/move", new { userId, direction, passingUserId });

    private static List<(Guid UserId, bool CanTakeCustomers)> Takers(JsonElement queue) =>
        [.. queue.EnumerateArray().Select(i => (i.GetProperty("userId").GetGuid(), i.GetProperty("canTakeCustomers").GetBoolean()))];

    [Fact]
    public async Task Move_up_swaps_with_the_member_above_and_enqueues_changed()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var x = await RepAsync(tenantId, Sales, a);
        var y = await RepAsync(tenantId, Sales, a);
        var z = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (x, UpQueueStatus.Available), (y, UpQueueStatus.Away), (z, UpQueueStatus.WithCustomer));

        // The neighbour is the next row whatever its status; statuses are kept.
        var answer = await JsonAsync(await MoveAsync(user, a, z, "up", passingUserId: y), HttpStatusCode.OK);
        Assert.Equal([x, z, y], answer.EnumerateArray().Select(i => i.GetProperty("userId").GetGuid()));
        Assert.Equal([1, 2, 3], answer.EnumerateArray().Select(i => i.GetProperty("position").GetInt32()));
        Assert.Equal([(x, 1, UpQueueStatus.Available), (z, 2, UpQueueStatus.WithCustomer), (y, 3, UpQueueStatus.Away)], await QueueAsync(tenantId, a));
        var changed = Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));
        Assert.Equal(["rooftopId"], changed.EnumerateObject().Select(p => p.Name));
        Assert.Equal(a, changed.GetProperty("rooftopId").GetGuid());

        // Down swaps with the member below.
        await JsonAsync(await MoveAsync(user, a, x, "down", passingUserId: z), HttpStatusCode.OK);
        Assert.Equal([(z, 1, UpQueueStatus.WithCustomer), (x, 2, UpQueueStatus.Available), (y, 3, UpQueueStatus.Away)], await QueueAsync(tenantId, a));
        Assert.Equal(2, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count);
    }

    [Fact]
    public async Task Move_down_from_the_bottom_is_refused_and_changes_nothing() => await MovePastTheEndAsync("down");

    [Fact]
    public async Task Move_up_from_the_top_is_refused_and_changes_nothing() => await MovePastTheEndAsync("up");

    /// <summary>A member at the end has no neighbour in that direction, so whoever the request names is not one.</summary>
    private async Task MovePastTheEndAsync(string direction)
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var x = await RepAsync(tenantId, Sales, a);
        var y = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (x, UpQueueStatus.Available), (y, UpQueueStatus.Available));
        // A gap in the positions, so that renumbering on a refused move would show as a change.
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<UpQueue>().Where(q => q.UserId == y).ExecuteUpdateAsync(u => u.SetProperty(q => q.Position, 5));

        var (moved, other) = direction == "up" ? (x, y) : (y, x);
        foreach (var passing in new[] { other, moved, Guid.NewGuid() })
            await QueueChangedAsync(await MoveAsync(user, a, moved, direction, passing));

        Assert.Equal([(x, 1, UpQueueStatus.Available), (y, 5, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));
    }

    /// <summary>The refusal of a move whose two people are not neighbours in that direction now.</summary>
    private static async Task QueueChangedAsync(HttpResponseMessage response)
    {
        var problem = await ProblemAsync(response, HttpStatusCode.Conflict, Conflict);
        Assert.Equal("The queue changed.", problem.GetProperty("title").GetString());
    }

    /// <summary>
    /// Review Focus 1 (Task 1 review, m1): a press made from a screen a walk-in has overtaken is refused, so it cannot undo the walk-in.
    /// Swapping against the current queue alone would not do: "move B up" would restore the order from before the walk-in took B.
    /// </summary>
    [Fact]
    public async Task Move_from_a_stale_screen_is_refused_and_a_fresh_one_passes()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var away = await RepAsync(tenantId, Sales, a);
        var taker = await RepAsync(tenantId, Sales, a);
        var third = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (away, UpQueueStatus.Away), (taker, UpQueueStatus.Available), (third, UpQueueStatus.Available));
        Assert.Equal(taker, (await WalkInOkAsync(user, a)).SalespersonId);
        (Guid, int, UpQueueStatus)[] afterWalkIn =
            [(away, 1, UpQueueStatus.Away), (third, 2, UpQueueStatus.Available), (taker, 3, UpQueueStatus.WithCustomer)];
        Assert.Equal(afterWalkIn, await QueueAsync(tenantId, a));

        // The screen still shows away, taker, third.
        await QueueChangedAsync(await MoveAsync(user, a, taker, "up", passingUserId: away));
        // The right neighbour in the other direction is not the neighbour in this one.
        await QueueChangedAsync(await MoveAsync(user, a, third, "up", passingUserId: taker));
        await QueueChangedAsync(await MoveAsync(user, a, third, "down", passingUserId: away));
        Assert.Equal(afterWalkIn, await QueueAsync(tenantId, a));
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed")); // the walk-in's only

        // From the reloaded screen.
        var answer = await JsonAsync(await MoveAsync(user, a, third, "up", passingUserId: away), HttpStatusCode.OK);
        Assert.Equal([third, away, taker], answer.EnumerateArray().Select(i => i.GetProperty("userId").GetGuid()));
        Assert.Equal(2, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count);
    }

    /// <summary>A change elsewhere in the queue does not refuse a move whose two people are still neighbours; the walk-in's taker stays at the bottom.</summary>
    [Fact]
    public async Task Move_passes_when_the_two_are_still_neighbours_after_a_walk_in()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var first = await RepAsync(tenantId, Sales, a);
        var second = await RepAsync(tenantId, Sales, a);
        var third = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (first, UpQueueStatus.Available), (second, UpQueueStatus.Available), (third, UpQueueStatus.Available));
        Assert.Equal(first, (await WalkInOkAsync(user, a)).SalespersonId); // now second, third, first

        await JsonAsync(await MoveAsync(user, a, third, "up", passingUserId: second), HttpStatusCode.OK);

        Assert.Equal(
            [(third, 1, UpQueueStatus.Available), (second, 2, UpQueueStatus.Available), (first, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));
    }

    /// <summary>
    /// Task 1 review, m2: a move waits for another transaction holding the queue lock, then is judged against the order that one committed.
    /// Here that transaction sends one member to the bottom, as a walk-in does.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_waits_for_the_queue_lock_and_is_judged_by_the_committed_order(bool stillNeighbours)
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var w = await RepAsync(tenantId, Sales, a);
        var x = await RepAsync(tenantId, Sales, a);
        var y = await RepAsync(tenantId, Sales, a);
        var z = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (w, UpQueueStatus.Available), (x, UpQueueStatus.Available), (y, UpQueueStatus.Available), (z, UpQueueStatus.Available));

        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        var queue = await Showroom.UpQueueService.LockAsync(holder, a, CancellationToken.None);

        // y passes x. Sending w to the bottom leaves them neighbours; sending x there does not.
        var move = MoveAsync(user, a, y, "up", passingUserId: x);
        await BlockedByAsync(spid, move);
        Showroom.UpQueueService.MoveToBottom(queue, queue.Single(q => q.UserId == (stillNeighbours ? w : x)));
        await holder.SaveChangesAsync();
        await tx.CommitAsync();

        if (stillNeighbours)
            await JsonAsync(await move, HttpStatusCode.OK);
        else
            await QueueChangedAsync(await move);
        Guid[] expected = stillNeighbours ? [y, x, z, w] : [w, y, z, x];
        Assert.Equal(expected.Select((id, i) => (id, i + 1, UpQueueStatus.Available)), await QueueAsync(tenantId, a));
        Assert.Equal(stillNeighbours ? 1 : 0, (await OutboxAsync(tenantId, "crm.upqueue.changed")).Count);
    }

    /// <summary>
    /// Returns once every one of <paramref name="work"/> waits for a lock <paramref name="spid"/> holds, directly or behind another of them;
    /// fails if one ends first.
    /// </summary>
    private async Task BlockedByAsync(short spid, params Task[] work)
    {
        await using var watcher = await Db.OpenAsync(Sql.AdminConnectionString);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        const string waiting = """
            WITH waiting AS (
                SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @s
                UNION ALL
                SELECT r.session_id FROM sys.dm_exec_requests AS r JOIN waiting AS w ON r.blocking_session_id = w.session_id)
            SELECT COUNT(DISTINCT session_id) FROM waiting
            """;
        while ((int)(await Db.ScalarAsync(watcher, waiting, ("@s", spid)))! < work.Length)
        {
            Assert.DoesNotContain(work, w => w.IsCompleted); // it did not wait for the lock
            Assert.True(DateTime.UtcNow < deadline, "not every request waited for the lock");
            await Task.Delay(25);
        }
    }

    private static async Task<short> SpidAsync(PlatformDbContext db) =>
        (await db.Database.SqlQueryRaw<short>("SELECT @@SPID AS Value").ToListAsync()).Single();

    [Fact]
    public async Task Move_of_a_non_member_is_NotInQueue()
    {
        var (_, tenantId, a, b) = await SetupAsync();
        var member = await RepAsync(tenantId, Sales, a);
        var elsewhere = await RepAsync(tenantId, Sales, a, b);
        await SeedQueueAsync(tenantId, a, (member, UpQueueStatus.Available));
        await SeedQueueAsync(tenantId, b, (elsewhere, UpQueueStatus.Available)); // in another store's queue only

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var service = new Showroom.UpQueueService(db, TestPeople.Directory(Sql));
            var result = await service.MoveAsync(a, elsewhere, Showroom.MoveDirection.Up, member, CancellationToken.None);
            Assert.Equal(Showroom.ShowroomOutcome.NotInQueue, result.Outcome);
        }

        Assert.Equal([(member, 1, UpQueueStatus.Available)], await QueueAsync(tenantId, a));
        Assert.Equal([(elsewhere, 1, UpQueueStatus.Available)], await QueueAsync(tenantId, b));
        Assert.Empty(await OutboxAsync(tenantId, "crm.upqueue.changed"));
    }

    [Fact]
    public async Task List_marks_a_disabled_member_and_one_without_lead_write_as_unable_to_take_customers()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var able = await RepAsync(tenantId, Sales, a);
        var disabled = await RepAsync(tenantId, Sales, a);
        var revoked = await RepAsync(tenantId, ReadOnly, a);
        await SetStatusAsync(tenantId, disabled, UserStatus.Disabled);
        await SeedQueueAsync(tenantId, a, (disabled, UpQueueStatus.Available), (revoked, UpQueueStatus.Available), (able, UpQueueStatus.Available));

        var queue = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK);
        Assert.Equal([(disabled, false), (revoked, false), (able, true)], Takers(queue));
        Assert.Equal(["canTakeCustomers", "displayName", "position", "status", "userId"],
            queue[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        // The answer to a change carries it too, and a manager can remove such a member.
        Assert.Equal([(revoked, false), (disabled, false), (able, true)],
            Takers(await JsonAsync(await MoveAsync(user, a, disabled, "down", passingUserId: revoked), HttpStatusCode.OK)));
        Assert.Equal([(revoked, false), (able, true)],
            Takers(await JsonAsync(await user.Client.DeleteAsync($"/api/showroom/{a}/up-queue/{disabled}"), HttpStatusCode.OK)));
    }

    /// <summary>Review Focus 4: the first entry that is Available and can take customers is the person an unnamed walk-in goes to.</summary>
    [Fact]
    public async Task CanTakeCustomers_matches_who_an_unnamed_walk_in_goes_to()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var disabled = await RepAsync(tenantId, Sales, a);
        var revoked = await RepAsync(tenantId, ReadOnly, a);
        var away = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        var last = await RepAsync(tenantId, Sales, a);
        await SetStatusAsync(tenantId, disabled, UserStatus.Disabled);
        await SeedQueueAsync(tenantId, a, (disabled, UpQueueStatus.Available), (revoked, UpQueueStatus.Available), (away, UpQueueStatus.Away),
            (next, UpQueueStatus.Available), (last, UpQueueStatus.Available));

        foreach (var expected in new[] { next, last })
        {
            var queue = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK);
            var named = queue.EnumerateArray().First(i => i.GetProperty("status").GetString() == "Available" && i.GetProperty("canTakeCustomers").GetBoolean());
            Assert.Equal(expected, named.GetProperty("userId").GetGuid());
            Assert.Equal(expected, (await WalkInOkAsync(user, a)).SalespersonId);
        }

        // Nobody is left by the flag, and the walk-in agrees.
        var after = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK);
        Assert.DoesNotContain(after.EnumerateArray(), i => i.GetProperty("status").GetString() == "Available" && i.GetProperty("canTakeCustomers").GetBoolean());
        await ProblemAsync(await WalkInAsync(user, a), HttpStatusCode.Conflict, NoSalespersonAvailable);
    }

    [Fact]
    public async Task CanTakeCustomers_equals_the_single_eligibility_check_for_every_member()
    {
        var (_, tenantId, a, b) = await SetupAsync();
        var writer = await RepAsync(tenantId, Sales, a);
        var twoRoles = await RepAsync(tenantId, Sales, a);
        await CrmTestData.GrantAsync(Sql, tenantId, twoRoles, Desk, a);
        var disabled = await RepAsync(tenantId, Sales, a);
        await SetStatusAsync(tenantId, disabled, UserStatus.Disabled);
        var invited = await RepAsync(tenantId, Sales, a);
        await SetStatusAsync(tenantId, invited, UserStatus.Invited);
        var reader = await RepAsync(tenantId, ReadOnly, a);
        var otherStore = await RepAsync(tenantId, Sales, b);
        var noRole = await RepAsync(tenantId, Sales);
        Guid[] members = [writer, twoRoles, disabled, invited, reader, otherStore, noRole];
        await SeedQueueAsync(tenantId, a, [.. members.Select(m => (m, UpQueueStatus.Available))]);

        await using var db = TenantScope.Create(Sql, tenantId);
        var queue = await new Showroom.UpQueueService(db, TestPeople.Directory(Sql)).ListAsync(a, CancellationToken.None);

        Assert.Equal(members, queue.Select(q => q.UserId));
        foreach (var entry in queue)
            Assert.Equal(await LeadRouter.IsEligibleAsync(db, entry.UserId, a, CancellationToken.None), entry.CanTakeCustomers);
        Assert.Equal([writer, twoRoles], queue.Where(q => q.CanTakeCustomers).Select(q => q.UserId));
    }

    /// <summary>A queue read is three statements (rows, names, who can take customers) however many members it has.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task List_reads_three_statements_whatever_the_queue_length(int members)
    {
        var (_, tenantId, a, _) = await SetupAsync();
        var reps = new List<Guid>();
        for (var i = 0; i < members; i++)
            reps.Add(await RepAsync(tenantId, Sales, a));
        await SeedQueueAsync(tenantId, a, [.. reps.Select(r => (r, UpQueueStatus.Available))]);

        var statements = new List<string>();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString)
            .LogTo((id, _) => id == RelationalEventId.CommandExecuting, e => statements.Add(e.ToString())).Options;
        await using var db = new PlatformDbContext(options, new TenantOnly(tenantId));
        var queue = await new Showroom.UpQueueService(db, TestPeople.Directory(Sql)).ListAsync(a, CancellationToken.None);

        Assert.Equal(members, queue.Count);
        Assert.All(queue, q => Assert.True(q.CanTakeCustomers));
        Assert.True(statements.Count == 3, string.Join("\n---\n", statements));
    }

    private sealed record TenantOnly(Guid? TenantId) : DealerPlatform.Data.Tenancy.ITenantContext
    {
        public Guid? UserId => null;
    }

    private async Task SetStatusAsync(Guid tenantId, Guid userId, UserStatus status)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await db.Set<User>().Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status));
    }

    // ---------------------------------------------------------------- CRM showroom Task 2: open visits, new or existing customer, who logged it

    private static async Task<(List<JsonElement> Visits, bool More)> OpenVisitsAsync(SignedInUser user, Guid rooftopId)
    {
        var body = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{rooftopId}/open-visits"), HttpStatusCode.OK);
        Assert.Equal(["more", "visits"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return ([.. body.GetProperty("visits").EnumerateArray()], body.GetProperty("more").GetBoolean());
    }

    private static IEnumerable<Guid> Ids(IEnumerable<JsonElement> visits) => visits.Select(v => v.GetProperty("id").GetGuid());

    /// <summary>Open visits that arrived at the times given (UTC), in that order.</summary>
    private async Task<List<Guid>> SeedVisitsAsync(Guid tenantId, Guid rooftopId, Guid customerId, Guid? salespersonId, params DateTime[] arrivals)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var visits = arrivals.Select(at => new ShowroomVisit
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, SalespersonId = salespersonId, ArrivedAt = at, UpType = UpType.Fresh,
        }).ToList();
        db.AddRange(visits);
        await db.SaveChangesAsync();
        return [.. visits.Select(v => v.Id)];
    }

    /// <summary>Review Focus 2: a visit nobody ended yesterday is on no "today" board, but it is among the open visits.</summary>
    [Fact]
    public async Task Open_visits_include_one_that_arrived_on_an_earlier_day()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Morgan", "Example");
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var ids = await SeedVisitsAsync(tenantId, a, customer, rep, now.AddHours(-50), now.AddMinutes(-20), now.AddMinutes(-10));
        await JsonAsync(await DepartAsync(user, ids[1]), HttpStatusCode.OK);

        var (visits, more) = await OpenVisitsAsync(user, a);

        Assert.Equal([ids[0], ids[2]], Ids(visits)); // oldest first; the ended one is not there
        Assert.False(more);
        Assert.Equal(("Morgan Example", customer, rep, "Fresh"),
            (visits[0].GetProperty("customerName").GetString(), visits[0].GetProperty("customerId").GetGuid(),
             visits[0].GetProperty("salespersonId").GetGuid(), visits[0].GetProperty("upType").GetString()));
        Assert.StartsWith("Rep ", visits[0].GetProperty("salespersonName").GetString());
        // The same row shape as the board.
        var board = await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/board"), HttpStatusCode.OK);
        Assert.DoesNotContain(ids[0], Ids(board.EnumerateArray()));
        Assert.Equal(
            ["arrivedAt", "customerId", "customerName", "departedAt", "id", "opportunityId", "outcome", "salespersonId", "salespersonName", "upType"],
            visits[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Open_visits_are_capped_at_the_newest_and_answered_oldest_first()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Morgan", "Example");
        var start = _api.Time.GetUtcNow().UtcDateTime.AddDays(-2);
        Assert.Equal(200, Showroom.ShowroomService.MaxOpenVisits);
        var ids = await SeedVisitsAsync(tenantId, a, customer, null, [.. Enumerable.Range(0, 201).Select(i => start.AddMinutes(i))]);

        var (visits, more) = await OpenVisitsAsync(user, a);
        Assert.True(more);
        Assert.Equal(ids.Skip(1), Ids(visits));

        // Exactly the cap: all of them, and no more.
        await JsonAsync(await DepartAsync(user, ids[100]), HttpStatusCode.OK);
        (visits, more) = await OpenVisitsAsync(user, a);
        Assert.False(more);
        Assert.Equal(ids.Where(id => id != ids[100]), Ids(visits));
    }

    [Fact]
    public async Task Open_visits_never_include_another_store()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Desk, b);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Morgan", "Example");
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var here = await SeedVisitsAsync(tenantId, a, customer, null, now.AddMinutes(-5));
        var there = await SeedVisitsAsync(tenantId, b, customer, null, now.AddMinutes(-4));

        Assert.Equal(here, Ids((await OpenVisitsAsync(user, a)).Visits));
        Assert.Equal(there, Ids((await OpenVisitsAsync(user, b)).Visits));
    }

    /// <summary>One read each of visits, customers and salespeople, however many visits there are; none of the names when nobody is in.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 3)]
    [InlineData(6, 3)]
    public async Task Open_visits_read_at_most_three_statements_whatever_their_number(int visits, int expected)
    {
        var (_, tenantId, a, _) = await SetupAsync();
        var now = _api.Time.GetUtcNow().UtcDateTime;
        for (var i = 0; i < visits; i++)
            await SeedVisitsAsync(tenantId, a, await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", $"Sample {i}"), await RepAsync(tenantId, Sales, a), now.AddMinutes(-i));

        var statements = new List<string>();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString)
            .LogTo((id, _) => id == RelationalEventId.CommandExecuting, e => statements.Add(e.ToString())).Options;
        await using var db = new PlatformDbContext(options, new TenantOnly(tenantId));
        // Neither the opportunities, the customers nor the clock are used by this read.
        var open = await new Showroom.ShowroomService(db, null!, null!, null!, _api.Time, TestPeople.Directory(Sql)).OpenVisitsAsync(a, CancellationToken.None);

        Assert.Equal(visits, open.Visits.Count);
        Assert.All(open.Visits, v => Assert.StartsWith("Pat Sample ", v.CustomerName));
        Assert.True(statements.Count == expected, string.Join("\n---\n", statements));
    }

    /// <summary>
    /// The two reads of a store's open visits, the list and "has this person another one" (which runs under the queue lock), always seek
    /// IX_ShowroomVisit_Open on the dealership and the store: the plan each really runs with, for the command EF sends. Left to itself SQL Server
    /// chooses by how many visits the average dealership has, so other dealerships' data decides whether a store's whole history is read. The
    /// seek must therefore be a forced one: that it is chosen here would say nothing about other data. The store has a history of ended
    /// visits, and another dealership has 2,000 visits nobody ended.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_visits_query_seeks_the_open_visit_index(bool ofOnePerson)
    {
        var (user, tenantId, a, _) = await SeedHistoryAsync();
        await using var db = TenantScope.Create(Sql, tenantId);
        var query = ofOnePerson ? Showroom.UpQueueService.OpenVisitsOf(db, a, user.UserId, Guid.NewGuid()) : Showroom.ShowroomService.OpenVisitsQuery(db, a);
        await using var command = query.CreateDbCommand();

        var plan = await PlanAsync(tenantId, command.CommandText, command.Parameters);

        // Every read of the visits: the operator, the index (none: the heap itself), whether it was forced, and what it seeks by.
        var reads = plan.Descendants().Where(e => e.Name.LocalName == "RelOp")
            .Select(op => (Operator: (string)op.Attribute("PhysicalOp")!, Read: op.Elements().FirstOrDefault(e => e.Elements().Any(o => o.Name.LocalName == "Object"))))
            .Where(r => (string?)r.Read?.Elements().First(e => e.Name.LocalName == "Object").Attribute("Table") == "[ShowroomVisit]")
            .Select(r => (Name: $"{r.Operator} {(string?)r.Read!.Elements().First(e => e.Name.LocalName == "Object").Attribute("Index")}",
                Forced: (string?)r.Read.Attribute("ForceSeek") is "true" or "1",
                By: string.Join(',', r.Read.Descendants().Where(e => e.Name.LocalName == "RangeColumns").SelectMany(e => e.Elements()).Select(c => (string?)c.Attribute("Column")))))
            .ToList();
        var why = $"The visits were read by: {string.Join("; ", reads)}.";
        Assert.True(reads.Contains(("Index Seek [IX_ShowroomVisit_Open]", true, "TenantId,RooftopId")), why);
        Assert.False(reads.Exists(r => r.Name.Contains("Scan", StringComparison.Ordinal)), why);
    }

    /// <summary>Neither read counts a deleted visit, an ended one, another store's or another dealership's.</summary>
    [Fact]
    public async Task Open_visits_leave_out_deleted_ones_and_other_stores_and_dealerships()
    {
        var (user, tenantId, a, b) = await SetupAsync();
        var (_, otherTenant, otherStore, _) = await SetupAsync();
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Morgan", "Example");
        var ids = await SeedVisitsAsync(tenantId, a, customer, user.UserId, now.AddMinutes(-9), now.AddMinutes(-8), now.AddMinutes(-7));
        await SeedVisitsAsync(tenantId, b, customer, user.UserId, now.AddMinutes(-6));
        await SeedVisitsAsync(otherTenant, otherStore, await CrmTestData.CustomerAsync(Sql, otherTenant, "Pat", "Sample"), null, now);
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<ShowroomVisit>().Where(v => v.Id == ids[0]).ExecuteUpdateAsync(u => u.SetProperty(v => v.IsDeleted, true));
        await JsonAsync(await DepartAsync(user, ids[1]), HttpStatusCode.OK);

        Assert.Equal([ids[2]], Ids((await OpenVisitsAsync(user, a)).Visits));

        await using var read = TenantScope.Create(Sql, tenantId);
        Task<bool> HasAsync(Guid store, Guid? except) => Showroom.UpQueueService.HasOpenVisitAsync(read, store, user.UserId, except, CancellationToken.None);
        Assert.True(await HasAsync(a, null));
        Assert.False(await HasAsync(a, ids[2]));
        Assert.True(await HasAsync(b, ids[2]));
        Assert.False(await HasAsync(otherStore, null)); // another dealership's store
        Assert.False(await Showroom.UpQueueService.HasOpenVisitAsync(read, a, Guid.NewGuid(), null, CancellationToken.None));
    }

    /// <summary>A store with 5 open visits and 1,995 ended ones, and another dealership with 2,000 open ones; the statistics are fresh.</summary>
    private async Task<(SignedInUser User, Guid TenantId, Guid A, Guid B)> SeedHistoryAsync()
    {
        var now = _api.Time.GetUtcNow().UtcDateTime;
        DateTime[] hourly = [.. Enumerable.Range(1, 2000).Select(i => now.AddHours(-i))];
        var (_, otherTenant, otherStore, _) = await SetupAsync();
        await SeedVisitsAsync(otherTenant, otherStore, await CrmTestData.CustomerAsync(Sql, otherTenant, "Pat", "Sample"), null, hourly);
        var store = await SetupAsync();
        await SeedVisitsAsync(store.TenantId, store.A, await CrmTestData.CustomerAsync(Sql, store.TenantId, "Morgan", "Example"), null, hourly);
        await using var db = TenantScope.Create(Sql, store.TenantId);
        await db.Set<ShowroomVisit>().Where(v => v.ArrivedAt < now.AddHours(-5)).ExecuteUpdateAsync(u => u.SetProperty(v => v.DepartedAt, now));
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE STATISTICS crm.ShowroomVisit WITH FULLSCAN");
        return store;
    }

    /// <summary>
    /// Runs <paramref name="sql"/> with its parameters, as the app sends it (sp_executesql), and returns the plan it ran with. The text is made
    /// unique, so a plan kept from another run of it is not reused.
    /// </summary>
    private async Task<System.Xml.Linq.XDocument> PlanAsync(Guid tenantId, string sql, System.Data.Common.DbParameterCollection parameters)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId); // the app login may not ask for a plan
        await Db.ExecAsync(admin, "SET STATISTICS XML ON");
        await using var command = admin.CreateCommand();
        command.CommandText = $"{sql}\n-- {Guid.NewGuid():N}";
        foreach (ICloneable p in parameters)
            command.Parameters.Add(p.Clone());
        await using var reader = await command.ExecuteReaderAsync();
        System.Xml.Linq.XDocument? plan = null;
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.GetName(0).Contains("XML Showplan", StringComparison.Ordinal))
                    plan = System.Xml.Linq.XDocument.Parse(reader.GetString(0));
            }
        }
        while (await reader.NextResultAsync());
        return plan ?? throw new InvalidOperationException("SQL Server sent no plan.");
    }

    [Fact]
    public async Task Start_reports_customerCreated_true_for_a_new_person_and_false_for_a_match_and_for_a_given_customer()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        async Task<(Guid CustomerId, bool Created)> StartAsync(Guid? customerId, object? newCustomer)
        {
            var body = await JsonAsync(await WalkInAsync(user, a, customerId, newCustomer, salespersonId: user.UserId), HttpStatusCode.Created);
            Assert.Equal(["customerCreated", "customerId", "endedEarlierVisitId", "opportunityId", "replayed", "salespersonId", "visitId"],
                body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            // Ended again: a second open visit of one customer on one day is refused.
            await JsonAsync(await DepartAsync(user, body.GetProperty("visitId").GetGuid()), HttpStatusCode.OK);
            return (body.GetProperty("customerId").GetGuid(), body.GetProperty("customerCreated").GetBoolean());
        }

        var person = new { firstName = "Morgan", lastName = "Example", phone = "+15550100123", email = "morgan@example.com" };
        var first = await StartAsync(null, person);
        Assert.True(first.Created);
        Assert.Equal((first.CustomerId, false), await StartAsync(null, person));       // the same email: the existing customer
        Assert.Equal((first.CustomerId, false), await StartAsync(first.CustomerId, null)); // named by id

        // Two customers share the phone and the last name: nobody is guessed, a new customer is made.
        var one = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Sample", phones: ["+15550100124"]);
        var two = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Sample", phones: ["+15550100124"]);
        var ambiguous = await StartAsync(null, new { firstName = "Pat", lastName = "Sample", phone = "+15550100124", email = (string?)null });
        Assert.True(ambiguous.Created);
        Assert.DoesNotContain(ambiguous.CustomerId, new[] { one, two });
    }

    [Fact]
    public async Task Visit_started_carries_the_actor()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await WalkInOkAsync(user, a, salespersonId: rep);
        await WalkInOkAsync(user, a, salespersonId: user.UserId);

        var started = await OutboxAsync(tenantId, "crm.showroom.visit_started");
        Assert.Equal(2, started.Count);
        Assert.All(started, e => Assert.Equal(user.UserId, e.GetProperty("actorUserId").GetGuid()));
        Assert.Equal(new[] { rep, user.UserId }.Order(), started.Select(e => e.GetProperty("salespersonId").GetGuid()).Order());

        // A message written before the member existed still reads.
        var old = JsonSerializer.Deserialize<Contracts.ShowroomVisitStartedEvent>(
            $$"""{ "visitId": "{{Guid.NewGuid()}}", "rooftopId": "{{a}}", "salespersonId": "{{rep}}" }""", JsonSerializerOptions.Web)!;
        Assert.Equal((a, rep, (Guid?)null), (old.RooftopId, old.SalespersonId, old.ActorUserId));
    }

    // ---------------------------------------------------------------- return visits, Task 1

    /// <summary>
    /// Moves the host clock to <paramref name="local"/> on a day two or three days ahead in <paramref name="zone"/>. Call before
    /// <see cref="SetupAsync"/>, so the session is issued on the moved clock. Returns that instant (UTC).
    /// </summary>
    private DateTime PinStoreTime(string zone, TimeOnly local)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, tz)).AddDays(2);
        var utc = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(local, DateTimeKind.Unspecified), tz);
        _api.Time.Advance(utc - now);
        return utc;
    }

    /// <summary>Everything a walk-in can write at a dealership, to show that a refusal or a replay wrote nothing.</summary>
    private Task<string> WrittenAsync(Guid tenantId) => ReadAsync(tenantId, async db => JsonSerializer.Serialize(new
    {
        Visits = await db.Set<ShowroomVisit>().OrderBy(v => v.Id).Select(v => new { v.Id, v.DepartedAt, v.Outcome, v.SalespersonId }).ToListAsync(),
        Queue = await db.Set<UpQueue>().OrderBy(q => q.Id).Select(q => new { q.UserId, q.Position, q.Status }).ToListAsync(),
        Opportunities = await db.Set<Opportunity>().OrderBy(o => o.Id).Select(o => new { o.Id, o.Stage, o.SalespersonId }).ToListAsync(),
        Customers = await db.Set<Customer>().CountAsync(),
        Emails = await db.Set<CustomerEmail>().CountAsync(),
        Phones = await db.Set<CustomerPhone>().CountAsync(),
        Activities = await db.Set<Activity>().CountAsync(),
        Events = await db.Set<OutboxMessage>().CountAsync(),
    }));

    private Task<ShowroomVisit> VisitAsync(Guid tenantId, Guid visitId) =>
        ReadAsync(tenantId, db => db.Set<ShowroomVisit>().AsNoTracking().SingleAsync(v => v.Id == visitId));

    private static Guid? GuidOrNull(JsonElement body, string name) =>
        body.GetProperty(name) is { ValueKind: not JsonValueKind.Null } value ? value.GetGuid() : null;

    [Fact]
    public async Task A_replayed_key_answers_the_first_visit_and_writes_nothing()
    {
        PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.Available));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var key = Guid.NewGuid();

        var first = await JsonAsync(await WalkInAsync(user, a, customer, clientKey: key), HttpStatusCode.Created);
        Assert.False(first.GetProperty("replayed").GetBoolean());
        Assert.Null(GuidOrNull(first, "endedEarlierVisitId"));
        Assert.Equal(key, (await VisitAsync(tenantId, first.GetProperty("visitId").GetGuid())).ClientKey);

        // Nobody is available any more and the customer is here: the key is judged before either.
        var written = await WrittenAsync(tenantId);
        await AssertReplayAsync(first, false, await WalkInAsync(user, a, customer, clientKey: key));
        Assert.Equal(written, await WrittenAsync(tenantId));

        // The same after the visit ended: the retry does not log a second one.
        await JsonAsync(await DepartAsync(user, first.GetProperty("visitId").GetGuid()), HttpStatusCode.OK);
        written = await WrittenAsync(tenantId);
        await AssertReplayAsync(first, false, await WalkInAsync(user, a, customer, clientKey: key));
        Assert.Equal(written, await WrittenAsync(tenantId));

        // A person typed as new: the replay still says that the customer was made.
        var typed = NewCustomer();
        var typedKey = Guid.NewGuid();
        var made = await JsonAsync(await WalkInAsync(user, a, newCustomer: typed, clientKey: typedKey), HttpStatusCode.Created);
        Assert.True(made.GetProperty("customerCreated").GetBoolean());
        written = await WrittenAsync(tenantId);
        await AssertReplayAsync(made, true, await WalkInAsync(user, a, newCustomer: typed, clientKey: typedKey));
        Assert.Equal(written, await WrittenAsync(tenantId));

        // That customer's second visit did not make them, and neither does its replay.
        await JsonAsync(await DepartAsync(user, made.GetProperty("visitId").GetGuid()), HttpStatusCode.OK);
        _api.Time.Advance(TimeSpan.FromMinutes(5));
        var secondKey = Guid.NewGuid();
        var second = await JsonAsync(await WalkInAsync(user, a, newCustomer: typed, clientKey: secondKey), HttpStatusCode.Created);
        Assert.False(second.GetProperty("customerCreated").GetBoolean());
        await AssertReplayAsync(second, false, await WalkInAsync(user, a, newCustomer: typed, clientKey: secondKey));

        static async Task AssertReplayAsync(JsonElement first, bool created, HttpResponseMessage response)
        {
            var again = await JsonAsync(response, HttpStatusCode.Created);
            Assert.True(again.GetProperty("replayed").GetBoolean());
            Assert.Equal(created, again.GetProperty("customerCreated").GetBoolean());
            foreach (var id in new[] { "visitId", "customerId", "opportunityId", "salespersonId", "endedEarlierVisitId" })
                Assert.Equal(GuidOrNull(first, id), GuidOrNull(again, id));
        }
    }

    [Fact]
    public async Task A_key_used_at_another_store_or_for_another_customer_is_a_conflict()
    {
        PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, b) = await SetupAsync();
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Desk, b);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var other = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Sample");
        var key = Guid.NewGuid();
        var first = await JsonAsync(await WalkInAsync(user, a, customer, salespersonId: user.UserId, clientKey: key), HttpStatusCode.Created);
        var written = await WrittenAsync(tenantId);

        await ProblemAsync(await WalkInAsync(user, b, customer, salespersonId: user.UserId, clientKey: key), HttpStatusCode.Conflict, Conflict);
        await ProblemAsync(await WalkInAsync(user, a, other, salespersonId: user.UserId, clientKey: key), HttpStatusCode.Conflict, Conflict);
        Assert.Equal(written, await WrittenAsync(tenantId));

        // The key of a visit that was deleted since is still used.
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<ShowroomVisit>().Where(v => v.Id == first.GetProperty("visitId").GetGuid()).ExecuteUpdateAsync(u => u.SetProperty(v => v.IsDeleted, true));
        await ProblemAsync(await WalkInAsync(user, a, customer, salespersonId: user.UserId, clientKey: key), HttpStatusCode.Conflict, Conflict);

        // Another dealership's keys are its own.
        var (stranger, _, store, _) = await SetupAsync();
        await JsonAsync(await WalkInAsync(stranger, store, salespersonId: stranger.UserId, clientKey: key), HttpStatusCode.Created);
    }

    /// <summary>
    /// The queue lock does not cover two stores: this walk-in has looked its key up (unused) and waits for the customer's row while another
    /// store's visit takes the key. The unique index refuses the insert, and the second run finds the key.
    /// </summary>
    [Fact]
    public async Task A_key_taken_at_another_store_in_the_middle_of_a_walk_in_is_a_conflict()
    {
        PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, b) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var key = Guid.NewGuid();

        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        await holder.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Customer WITH (UPDLOCK, ROWLOCK) WHERE Id = {customer}");
        var walkIn = WalkInAsync(user, a, customer, salespersonId: user.UserId, clientKey: key);
        await BlockedByAsync(spid, walkIn); // on the customer's row, which comes after the key lookup
        var elsewhere = new ShowroomVisit
        {
            TenantId = tenantId, RooftopId = b, CustomerId = customer, UpType = UpType.Fresh, ArrivedAt = _api.Time.GetUtcNow().UtcDateTime, ClientKey = key,
        };
        holder.Add(elsewhere);
        await holder.SaveChangesAsync();
        await tx.CommitAsync();

        await ProblemAsync(await walkIn, HttpStatusCode.Conflict, Conflict);
        Assert.Equal([elsewhere.Id], await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().Select(v => v.Id).ToListAsync()));
        Assert.Empty(await OutboxAsync(tenantId, "crm.showroom.visit_started"));
    }

    /// <summary>Ten to midnight and ten past, at the store: two store days, one UTC date.</summary>
    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Pacific/Kiritimati")]
    public async Task An_open_visit_from_an_earlier_store_day_is_ended_and_a_new_one_recorded(string zone)
    {
        var now = PinStoreTime(zone, new TimeOnly(0, 10));
        var (user, tenantId, a, _) = await SetupAsync(zone: zone);
        var next = await RepAsync(tenantId, Sales, a);
        var before = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (next, UpQueueStatus.Available), (before, UpQueueStatus.WithCustomer));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var arrived = now.AddMinutes(-20);
        Assert.Equal(DateOnly.FromDateTime(arrived), DateOnly.FromDateTime(now));
        var old = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, before, arrived));
        var key = Guid.NewGuid();

        var body = await JsonAsync(await WalkInAsync(user, a, customer, clientKey: key), HttpStatusCode.Created);

        Assert.Equal((old, false), (GuidOrNull(body, "endedEarlierVisitId"), body.GetProperty("replayed").GetBoolean()));
        Assert.Equal(next, body.GetProperty("salespersonId").GetGuid());
        var ended = await VisitAsync(tenantId, old);
        var started = await VisitAsync(tenantId, body.GetProperty("visitId").GetGuid());
        Assert.Equal((EndedByReturn, (DateTime?)started.ArrivedAt), (ended.Outcome, ended.DepartedAt));
        Assert.Equal((null, UpType.Fresh), (started.DepartedAt, started.UpType)); // the up type stays as sent
        // The earlier salesperson is free again where they stood; the next one up took the turn.
        Assert.Equal([(before, 1, UpQueueStatus.Available), (next, 2, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        var events = await ReadAsync(tenantId, db => db.Set<OutboxMessage>().OrderBy(m => m.OccurredAt).ThenBy(m => m.Id).Select(m => m.RoutingKey).ToListAsync());
        Assert.Equal(["crm.showroom.visit_ended", "crm.showroom.visit_started", "crm.upqueue.changed"], events);
        var endedEvent = Assert.Single(await OutboxAsync(tenantId, "crm.showroom.visit_ended"));
        Assert.Equal((old, before), (endedEvent.GetProperty("visitId").GetGuid(), endedEvent.GetProperty("salespersonId").GetGuid()));

        // A retry says the same, the visit it ended included.
        var written = await WrittenAsync(tenantId);
        var again = await JsonAsync(await WalkInAsync(user, a, customer, clientKey: key), HttpStatusCode.Created);
        Assert.Equal((old, true), (GuidOrNull(again, "endedEarlierVisitId"), again.GetProperty("replayed").GetBoolean()));
        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    [Fact]
    public async Task The_salesperson_an_earlier_day_visit_held_can_take_the_new_one()
    {
        var now = PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.WithCustomer));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        // Two old visits of one customer, both with the only salesperson: each is ended, and only then is the salesperson free.
        var old = await SeedVisitsAsync(tenantId, a, customer, rep, now.AddDays(-2), now.AddDays(-1));

        var body = await JsonAsync(await WalkInAsync(user, a, customer), HttpStatusCode.Created);

        Assert.Equal((rep, old[1]), (body.GetProperty("salespersonId").GetGuid(), GuidOrNull(body, "endedEarlierVisitId")));
        foreach (var id in old)
            Assert.Equal(EndedByReturn, (await VisitAsync(tenantId, id)).Outcome);
        Assert.Equal([(rep, 1, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
        Assert.Equal(2, (await OutboxAsync(tenantId, "crm.showroom.visit_ended")).Count);
        Assert.Single(await OutboxAsync(tenantId, "crm.upqueue.changed"));
    }

    [Fact]
    public async Task An_earlier_day_visit_stays_open_when_nobody_can_take_the_customer()
    {
        var now = PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.WithCustomer));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var someoneElse = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Sample");
        await SeedVisitsAsync(tenantId, a, customer, rep, now.AddDays(-1));
        await SeedVisitsAsync(tenantId, a, someoneElse, rep, now.AddMinutes(-10)); // so the salesperson stays with a customer
        var written = await WrittenAsync(tenantId);

        await ProblemAsync(await WalkInAsync(user, a, customer), HttpStatusCode.Conflict, NoSalespersonAvailable);

        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    /// <summary>Half past eight in the evening at the store; the open visit arrived three hours before, on the previous UTC date.</summary>
    [Fact]
    public async Task An_open_visit_from_today_refuses_the_walk_in()
    {
        var now = PinStoreTime(Eastern, new TimeOnly(20, 30));
        var (user, tenantId, a, b) = await SetupAsync();
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Desk, b);
        var rep = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.WithCustomer), (next, UpQueueStatus.Available));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var arrived = now.AddHours(-3);
        Assert.NotEqual(DateOnly.FromDateTime(arrived), DateOnly.FromDateTime(now));
        // One from an earlier day too: today's refuses, and nothing is ended.
        var visits = await SeedVisitsAsync(tenantId, a, customer, rep, now.AddDays(-1), arrived);
        var written = await WrittenAsync(tenantId);

        await AssertRefusedAsync(await WalkInAsync(user, a, customer, clientKey: Guid.NewGuid()));
        await AssertRefusedAsync(await WalkInAsync(user, a, customer, salespersonId: next));
        // Also when nobody could take them.
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<UpQueue>().Where(q => q.UserId == next).ExecuteUpdateAsync(u => u.SetProperty(q => q.Status, UpQueueStatus.Away));
        await AssertRefusedAsync(await WalkInAsync(user, a, customer));
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<UpQueue>().Where(q => q.UserId == next).ExecuteUpdateAsync(u => u.SetProperty(q => q.Status, UpQueueStatus.Available));
        Assert.Equal(written, await WrittenAsync(tenantId));

        // Another store has its own showroom.
        await JsonAsync(await WalkInAsync(user, b, customer, salespersonId: user.UserId), HttpStatusCode.Created);

        async Task AssertRefusedAsync(HttpResponseMessage response)
        {
            var problem = await ProblemAsync(response, HttpStatusCode.Conflict, AlreadyHere);
            Assert.Equal((visits[1], rep), (problem.GetProperty("visitId").GetGuid(), problem.GetProperty("salespersonId").GetGuid()));
            Assert.Equal((await VisitAsync(tenantId, visits[1])).ArrivedAt, problem.GetProperty("arrivedAt").GetDateTime());
        }
    }

    [Fact]
    public async Task A_typed_customer_who_matches_someone_here_today_is_refused_and_nothing_is_kept()
    {
        var now = PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample", phones: ["+15550100125"]);
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, null, now.AddMinutes(-5)));
        var written = await WrittenAsync(tenantId);

        // Matched by phone and last name; the email is new to them and would be added.
        var problem = await ProblemAsync(
            await WalkInAsync(user, a, salespersonId: user.UserId,
                newCustomer: new { firstName = "Jordan", lastName = "Sample", phone = "+15550100125", email = "jordan.sample@example.com" }),
            HttpStatusCode.Conflict, AlreadyHere);

        Assert.Equal((visit, (Guid?)null), (problem.GetProperty("visitId").GetGuid(), GuidOrNull(problem, "salespersonId")));
        Assert.Equal(written, await WrittenAsync(tenantId));
        Assert.False(await ReadAsync(tenantId, db => db.Set<CustomerEmail>().AnyAsync(e => e.Address == "jordan.sample@example.com")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Mars Standard Time")]
    public async Task A_store_with_no_time_zone_refuses_as_today(string? zone)
    {
        var (user, tenantId, a, _) = await SetupAsync(zone: zone);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, null, _api.Time.GetUtcNow().UtcDateTime.AddDays(-3)));

        var problem = await ProblemAsync(await WalkInAsync(user, a, customer, salespersonId: user.UserId), HttpStatusCode.Conflict, AlreadyHere);
        Assert.Equal(visit, problem.GetProperty("visitId").GetGuid());
        Assert.Null((await VisitAsync(tenantId, visit)).DepartedAt);

        // Somebody who is not here is logged as ever.
        await WalkInOkAsync(user, a, salespersonId: user.UserId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_walk_ins_at_once_for_one_customer_make_one_visit(bool typed)
    {
        PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var reps = new[] { await RepAsync(tenantId, Sales, a), await RepAsync(tenantId, Sales, a) };
        await SeedQueueAsync(tenantId, a, [.. reps.Select(r => (r, UpQueueStatus.Available))]);
        Guid? customer = typed ? null : await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var person = NewCustomer();

        // Both have reached the store's queue lock before either may go on.
        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        await Showroom.UpQueueService.LockAsync(holder, a, CancellationToken.None);
        var calls = Enumerable.Range(0, 2).Select(_ => WalkInAsync(user, a, customer, person, clientKey: Guid.NewGuid())).ToArray();
        await BlockedByAsync(spid, calls);
        await tx.CommitAsync();
        var responses = (await Task.WhenAll(calls)).OrderBy(r => r.StatusCode).ToList();

        var logged = await JsonAsync(responses[0], HttpStatusCode.Created);
        var refused = await ProblemAsync(responses[1], HttpStatusCode.Conflict, AlreadyHere);
        Assert.Equal(logged.GetProperty("visitId").GetGuid(), refused.GetProperty("visitId").GetGuid());
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<ShowroomVisit>().CountAsync()));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Equal([(reps[1], 1, UpQueueStatus.Available), (reps[0], 2, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
    }

    [Fact]
    public async Task Visits_that_are_already_double_can_each_be_ended()
    {
        var now = PinStoreTime(Eastern, new TimeOnly(12, 0));
        var (user, tenantId, a, _) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var visits = await SeedVisitsAsync(tenantId, a, customer, null, now.AddMinutes(-20), now.AddMinutes(-10));

        foreach (var id in visits)
        {
            await ProblemAsync(await WalkInAsync(user, a, customer, salespersonId: user.UserId), HttpStatusCode.Conflict, AlreadyHere);
            await JsonAsync(await DepartAsync(user, id), HttpStatusCode.OK);
            Assert.Equal("Test drive, will return", (await VisitAsync(tenantId, id)).Outcome);
        }

        await WalkInOkAsync(user, a, customer, salespersonId: user.UserId);
    }

    // ---------------------------------------------------------------- return visits, Task 2: call the salesperson, hand a visit over

    private const string CalledKey = "crm.showroom.visit_called";
    private const string HandedOverKey = "crm.showroom.visit_handed_over";

    private static Task<HttpResponseMessage> CallAsync(SignedInUser user, Guid visitId) =>
        user.Client.PostAsync(new Uri($"/api/showroom/visits/{visitId}/call", UriKind.Relative), null);

    private static async Task<bool> CalledAsync(SignedInUser user, Guid visitId) =>
        (await JsonAsync(await CallAsync(user, visitId), HttpStatusCode.OK)).GetProperty("called").GetBoolean();

    private static Task<HttpResponseMessage> HandOverAsync(SignedInUser user, Guid visitId, string to, Guid? expectedSalespersonId) =>
        user.Client.PostAsJsonAsync($"/api/showroom/visits/{visitId}/handover", new { to, expectedSalespersonId });

    private static async Task<Guid> HandedToAsync(SignedInUser user, Guid visitId, string to, Guid? expectedSalespersonId) =>
        (await JsonAsync(await HandOverAsync(user, visitId, to, expectedSalespersonId), HttpStatusCode.OK)).GetProperty("salespersonId").GetGuid();

    private Task<List<Activity>> NotesAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().Where(a => a.Kind == ActivityKind.Note).OrderBy(a => a.OccurredAt).ToListAsync());

    private Task<List<string>> EventsAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<OutboxMessage>().OrderBy(m => m.OccurredAt).ThenBy(m => m.Id).Select(m => m.RoutingKey).ToListAsync());

    private async Task RenameAsync(Guid tenantId, Guid userId, string name) =>
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, tenantId, userId, $"p{Guid.NewGuid():N}@example.test", name);

    [Fact]
    public async Task A_call_tells_the_salesperson_and_is_recorded_once_a_minute()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (rep, UpQueueStatus.Available));
        var (visit, customer, opportunity, _) = await WalkInOkAsync(user, a);
        var before = await VisitAsync(tenantId, visit);

        Assert.True(await CalledAsync(user, visit));

        var called = Assert.Single(await OutboxAsync(tenantId, CalledKey));
        Assert.Equal(["actorUserId", "rooftopId", "salespersonId", "visitId"], called.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal((visit, a, rep, user.UserId), (called.GetProperty("visitId").GetGuid(), called.GetProperty("rooftopId").GetGuid(),
            called.GetProperty("salespersonId").GetGuid(), called.GetProperty("actorUserId").GetGuid()));
        // Ids, not names, in the database; and no user, or the note would count as an answer to the customer's last message.
        var note = Assert.Single(await NotesAsync(tenantId));
        Assert.Equal($"{{user:{user.UserId}}} asked {{user:{rep}}} to come back to the customer.", note.Body);
        Assert.Equal((customer, opportunity, null, null, "visit_called"), (note.CustomerId, note.OpportunityId, note.UserId, note.Direction, note.Outcome));
        Assert.Equal((before.SalespersonId, before.DepartedAt), ((await VisitAsync(tenantId, visit)).SalespersonId, (await VisitAsync(tenantId, visit)).DepartedAt));

        var written = await WrittenAsync(tenantId);
        _api.Time.Advance(TimeSpan.FromSeconds(58));
        Assert.False(await CalledAsync(user, visit));
        Assert.Equal(written, await WrittenAsync(tenantId));
        _api.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.True(await CalledAsync(user, visit));
        Assert.Equal(2, (await OutboxAsync(tenantId, CalledKey)).Count);

        // The minute is the visit's own: the customer's next one can be called for at once.
        await JsonAsync(await DepartAsync(user, visit), HttpStatusCode.OK);
        _api.Time.Advance(TimeSpan.FromSeconds(1));
        var next = await WalkInOkAsync(user, a, customer);
        Assert.Equal(opportunity, next.OpportunityId);
        Assert.True(await CalledAsync(user, next.VisitId));
    }

    [Fact]
    public async Task Two_calls_at_once_are_one()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var rep = await RepAsync(tenantId, Sales, a);
        var visit = (await WalkInOkAsync(user, a, salespersonId: rep)).VisitId;

        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        await Showroom.UpQueueService.LockAsync(holder, a, CancellationToken.None);
        var calls = Enumerable.Range(0, 2).Select(_ => CalledAsync(user, visit)).ToArray();
        await BlockedByAsync(spid, calls);
        await tx.CommitAsync();

        Assert.Equal([false, true], (await Task.WhenAll(calls)).Order());
        Assert.Single(await OutboxAsync(tenantId, CalledKey));
        Assert.Single(await NotesAsync(tenantId));
    }

    /// <summary>Task 3 review, m2: "not sent" says that the person who has the visit now was told within the minute, not somebody before them.</summary>
    [Fact]
    public async Task A_call_after_a_handover_tells_the_new_salesperson_at_once()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var first = await RepAsync(tenantId, Sales, a);
        var second = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (second, UpQueueStatus.Available));
        var visit = (await WalkInOkAsync(user, a, salespersonId: first)).VisitId;
        Assert.True(await CalledAsync(user, visit));
        _api.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(second, await HandedToAsync(user, visit, "next", first));

        Assert.True(await CalledAsync(user, visit));

        Assert.Equal([first, second], (await OutboxAsync(tenantId, CalledKey)).Select(e => e.GetProperty("salespersonId").GetGuid()));
        _api.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await CalledAsync(user, visit));
        Assert.Equal(2, (await OutboxAsync(tenantId, CalledKey)).Count);
    }

    [Fact]
    public async Task A_call_for_a_visit_with_no_salesperson_or_an_ended_visit_sends_nothing()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var nobodys = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, null, _api.Time.GetUtcNow().UtcDateTime));
        var own = (await WalkInOkAsync(user, a, salespersonId: user.UserId)).VisitId;
        var ended = (await WalkInOkAsync(user, a, salespersonId: await RepAsync(tenantId, Sales, a))).VisitId;
        await JsonAsync(await DepartAsync(user, ended), HttpStatusCode.OK);
        var written = await WrittenAsync(tenantId);

        Assert.False(await CalledAsync(user, nobodys));
        Assert.False(await CalledAsync(user, own)); // nobody calls themselves
        await ProblemAsync(await CallAsync(user, ended), HttpStatusCode.Conflict, VisitAlreadyEnded);

        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    [Fact]
    public async Task Hand_over_to_the_next_person_up_takes_that_persons_turn()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var first = await RepAsync(tenantId, Sales, a);
        var second = await RepAsync(tenantId, Sales, a);
        var third = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (first, UpQueueStatus.Available), (second, UpQueueStatus.Available), (third, UpQueueStatus.Available));
        var (visit, customer, opportunity, taken) = await WalkInOkAsync(user, a); // now second, third, first
        Assert.Equal(first, taken);
        var before = (await EventsAsync(tenantId)).Count;

        Assert.Equal(second, await HandedToAsync(user, visit, "next", first));

        Assert.Equal((second, null), ((await VisitAsync(tenantId, visit)).SalespersonId, (await VisitAsync(tenantId, visit)).DepartedAt));
        Assert.Equal([(third, 1, UpQueueStatus.Available), (first, 2, UpQueueStatus.Available), (second, 3, UpQueueStatus.WithCustomer)],
            await QueueAsync(tenantId, a));
        Assert.Equal(second, await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == opportunity).Select(o => o.SalespersonId).SingleAsync()));
        Assert.Equal([HandedOverKey, "crm.upqueue.changed"], (await EventsAsync(tenantId)).Skip(before));
        var handed = Assert.Single(await OutboxAsync(tenantId, HandedOverKey));
        Assert.Equal(["actorUserId", "fromUserId", "rooftopId", "toUserId", "visitId"], handed.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal((visit, a, first, second, user.UserId), (handed.GetProperty("visitId").GetGuid(), handed.GetProperty("rooftopId").GetGuid(),
            handed.GetProperty("fromUserId").GetGuid(), handed.GetProperty("toUserId").GetGuid(), handed.GetProperty("actorUserId").GetGuid()));
        var note = Assert.Single(await NotesAsync(tenantId));
        Assert.Equal($"The visit was handed from {{user:{first}}} to {{user:{second}}}.", note.Body);
        Assert.Equal((customer, opportunity, null, "visit_handed_over"), (note.CustomerId, note.OpportunityId, note.UserId, note.Outcome));
    }

    [Fact]
    public async Task Hand_over_keeps_an_earlier_salesperson_busy_with_another_customer()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var busy = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (busy, UpQueueStatus.Available), (next, UpQueueStatus.Available));
        var visit = (await WalkInOkAsync(user, a, salespersonId: busy)).VisitId;
        await WalkInOkAsync(user, a, salespersonId: busy);

        Assert.Equal(next, await HandedToAsync(user, visit, "next", busy));

        Assert.Equal([(busy, 1, UpQueueStatus.WithCustomer), (next, 2, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
    }

    [Fact]
    public async Task Hand_over_moves_the_opportunity_only_when_it_was_nobodys_or_the_earlier_salespersons_and_is_open()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var from = await RepAsync(tenantId, Sales, a);
        var other = await RepAsync(tenantId, Sales, a);
        foreach (var (owner, stage, moves) in new (Guid?, OpportunityStage, bool)[]
                 {
                     (from, OpportunityStage.Showed, true), (null, OpportunityStage.Showed, true), (other, OpportunityStage.Showed, false),
                     (from, OpportunityStage.Sold, false), (from, OpportunityStage.Lost, false),
                 })
        {
            var (visit, _, opportunity, _) = await WalkInOkAsync(user, a, salespersonId: from);
            await using (var db = TenantScope.Create(Sql, tenantId))
            {
                var row = await db.Set<Opportunity>().SingleAsync(o => o.Id == opportunity);
                (row.SalespersonId, row.Stage) = (owner, stage);
                if (stage is OpportunityStage.Sold or OpportunityStage.Lost)
                    row.ClosedAt = DateTime.UtcNow;
                if (stage == OpportunityStage.Lost)
                    row.LostReason = "gone";
                await db.SaveChangesAsync();
            }

            Assert.Equal(user.UserId, await HandedToAsync(user, visit, "me", from));

            Assert.Equal(moves ? user.UserId : owner,
                await ReadAsync(tenantId, db => db.Set<Opportunity>().Where(o => o.Id == opportunity).Select(o => o.SalespersonId).SingleAsync()));
        }
    }

    [Fact]
    public async Task Hand_over_skips_the_visits_own_salesperson_and_people_who_cannot_take_customers()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var own = await RepAsync(tenantId, Sales, a);
        var disabled = await RepAsync(tenantId, Sales, a);
        await SetStatusAsync(tenantId, disabled, UserStatus.Disabled);
        var reader = await RepAsync(tenantId, ReadOnly, a);
        var away = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, own, _api.Time.GetUtcNow().UtcDateTime));
        await SeedQueueAsync(tenantId, a, (own, UpQueueStatus.Available), (disabled, UpQueueStatus.Available), (reader, UpQueueStatus.Available),
            (away, UpQueueStatus.Away), (next, UpQueueStatus.Available));

        Assert.Equal(next, await HandedToAsync(user, visit, "next", own));

        Assert.Equal([own, disabled, reader, away, next], (await QueueAsync(tenantId, a)).Select(q => q.UserId));
    }

    [Fact]
    public async Task Hand_over_with_nobody_available_changes_nothing()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var own = await RepAsync(tenantId, Sales, a);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, own, _api.Time.GetUtcNow().UtcDateTime));

        // An empty queue, then one with the visit's own salesperson only.
        foreach (var seed in new[] { false, true })
        {
            if (seed)
                await SeedQueueAsync(tenantId, a, (own, UpQueueStatus.Available));
            var written = await WrittenAsync(tenantId);
            await ProblemAsync(await HandOverAsync(user, visit, "next", own), HttpStatusCode.Conflict, NoSalespersonAvailable);
            Assert.Equal(written, await WrittenAsync(tenantId));
        }
    }

    [Fact]
    public async Task A_salesperson_may_take_the_visit_and_no_turn_is_taken()
    {
        var (user, tenantId, a, _) = await SetupAsync(Sales);
        var own = await RepAsync(tenantId, Sales, a);
        var other = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (user.UserId, UpQueueStatus.Available), (other, UpQueueStatus.Available), (own, UpQueueStatus.WithCustomer));
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, own, now));

        Assert.Equal(user.UserId, await HandedToAsync(user, visit, "me", own));

        Assert.Equal([(user.UserId, 1, UpQueueStatus.WithCustomer), (other, 2, UpQueueStatus.Available), (own, 3, UpQueueStatus.Available)],
            await QueueAsync(tenantId, a));
        Assert.Equal([HandedOverKey, "crm.upqueue.changed"], await EventsAsync(tenantId));

        // It is theirs, as they know: nothing to do.
        var written = await WrittenAsync(tenantId);
        Assert.Equal(user.UserId, await HandedToAsync(user, visit, "me", user.UserId));
        // It is theirs, but they thought otherwise (the same request sent twice).
        await ProblemAsync(await HandOverAsync(user, visit, "me", own), HttpStatusCode.Conflict, Conflict);
        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    [Fact]
    public async Task A_visit_with_no_salesperson_can_be_taken_by_someone_not_in_the_queue()
    {
        var (user, tenantId, a, _) = await SetupAsync(Sales);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample");
        var visit = Assert.Single(await SeedVisitsAsync(tenantId, a, customer, null, _api.Time.GetUtcNow().UtcDateTime));

        Assert.Equal(user.UserId, await HandedToAsync(user, visit, "me", null));

        Assert.Empty(await QueueAsync(tenantId, a));
        Assert.Equal([HandedOverKey], await EventsAsync(tenantId));
        Assert.Equal(JsonValueKind.Null, Assert.Single(await OutboxAsync(tenantId, HandedOverKey)).GetProperty("fromUserId").ValueKind);
        Assert.Equal($"The visit was handed to {{user:{user.UserId}}}.", Assert.Single(await NotesAsync(tenantId)).Body);
    }

    /// <summary>Task 2 review, m3: the expected salesperson is judged on the locked visit, so of two presses at once one goes through.</summary>
    [Fact]
    public async Task Two_handovers_at_once_are_one()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var own = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        var other = await RepAsync(tenantId, Sales, a);
        var visit = (await WalkInOkAsync(user, a, salespersonId: own)).VisitId;
        await SeedQueueAsync(tenantId, a, (next, UpQueueStatus.Available), (other, UpQueueStatus.Available));

        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        await Showroom.UpQueueService.LockAsync(holder, a, CancellationToken.None);
        var presses = Enumerable.Range(0, 2).Select(_ => HandOverAsync(user, visit, "next", own)).ToArray();
        await BlockedByAsync(spid, presses);
        await tx.CommitAsync();
        var answers = (await Task.WhenAll(presses)).OrderBy(r => r.StatusCode).ToList();

        Assert.Equal(next, (await JsonAsync(answers[0], HttpStatusCode.OK)).GetProperty("salespersonId").GetGuid());
        await ProblemAsync(answers[1], HttpStatusCode.Conflict, Conflict);
        Assert.Equal(next, (await VisitAsync(tenantId, visit)).SalespersonId);
        Assert.Single(await OutboxAsync(tenantId, HandedOverKey));
        Assert.Single(await NotesAsync(tenantId));
        Assert.Equal([(other, 1, UpQueueStatus.Available), (next, 2, UpQueueStatus.WithCustomer)], await QueueAsync(tenantId, a));
    }

    /// <summary>The same for an end of the visit: whichever comes first, nobody is left with a customer who has gone.</summary>
    [Fact]
    public async Task A_handover_and_an_end_of_the_visit_at_once_take_turns()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var own = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (own, UpQueueStatus.Available), (next, UpQueueStatus.Available));
        var visit = (await WalkInOkAsync(user, a, salespersonId: own)).VisitId;

        await using var holder = TenantScope.Create(Sql, tenantId);
        await using var tx = await holder.Database.BeginTransactionAsync();
        var spid = await SpidAsync(holder);
        await Showroom.UpQueueService.LockAsync(holder, a, CancellationToken.None);
        var handOver = HandOverAsync(user, visit, "next", own);
        var depart = DepartAsync(user, visit);
        await BlockedByAsync(spid, handOver, depart);
        await tx.CommitAsync();

        await JsonAsync(await depart, HttpStatusCode.OK);
        var handedOver = (await handOver).StatusCode == HttpStatusCode.OK;
        if (!handedOver)
            await ProblemAsync(await handOver, HttpStatusCode.Conflict, Conflict); // it had ended
        var ended = await VisitAsync(tenantId, visit);
        Assert.NotNull(ended.DepartedAt);
        Assert.Equal(handedOver ? next : own, ended.SalespersonId);
        Assert.Equal(ended.SalespersonId, Assert.Single(await OutboxAsync(tenantId, "crm.showroom.visit_ended")).GetProperty("salespersonId").GetGuid());
        Assert.Equal(handedOver ? 1 : 0, (await OutboxAsync(tenantId, HandedOverKey)).Count);
        Assert.All(await QueueAsync(tenantId, a), q => Assert.Equal(UpQueueStatus.Available, q.Status));
    }

    /// <summary>
    /// The route asks for the same permission as the queue's own rule, so only a person whose permission was taken away a moment ago (the
    /// request still sees it, for up to a minute) gets as far as this check.
    /// </summary>
    [Fact]
    public async Task Someone_who_cannot_take_customers_here_cannot_take_the_visit()
    {
        var (user, tenantId, a, _) = await SetupAsync(Sales);
        var own = await RepAsync(tenantId, Sales, a);
        var visit = (await WalkInOkAsync(user, a, salespersonId: own)).VisitId; // their permissions are cached now
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<UserRooftopRole>().Where(r => r.UserId == user.UserId).ExecuteDeleteAsync();
        var written = await WrittenAsync(tenantId);

        var problem = await ProblemAsync(await HandOverAsync(user, visit, "me", own), HttpStatusCode.BadRequest, ValidationFailed);

        Assert.Equal("You cannot take customers at this store.", problem.GetProperty("errors").GetProperty("to").GetString());
        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    [Fact]
    public async Task Hand_over_of_a_visit_whose_salesperson_changed_is_a_conflict()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var own = await RepAsync(tenantId, Sales, a);
        var next = await RepAsync(tenantId, Sales, a);
        await SeedQueueAsync(tenantId, a, (next, UpQueueStatus.Available));
        var visit = (await WalkInOkAsync(user, a, salespersonId: own)).VisitId;
        var written = await WrittenAsync(tenantId);

        foreach (var to in new[] { "next", "me" })
        {
            foreach (var expected in new Guid?[] { next, null })
            {
                var problem = await ProblemAsync(await HandOverAsync(user, visit, to, expected), HttpStatusCode.Conflict, Conflict);
                Assert.Equal("The visit changed.", problem.GetProperty("title").GetString());
            }
        }
        Assert.Equal(written, await WrittenAsync(tenantId));

        // An ended visit is one too.
        await JsonAsync(await DepartAsync(user, visit), HttpStatusCode.OK);
        written = await WrittenAsync(tenantId);
        foreach (var to in new[] { "next", "me" })
            await ProblemAsync(await HandOverAsync(user, visit, to, own), HttpStatusCode.Conflict, Conflict);
        Assert.Equal(written, await WrittenAsync(tenantId));
    }

    /// <summary>
    /// The notes store ids; the timeline and the customer page answer names, somebody without a readable name included. What a person typed is
    /// left as it is, even when it looks like such a note.
    /// </summary>
    [Fact]
    public async Task The_notes_of_a_visit_are_read_with_names()
    {
        var (user, tenantId, a, _) = await SetupAsync([.. Desk, "customer.read", "customer.write"]);
        var rep = await RepAsync(tenantId, Sales, a);
        await RenameAsync(tenantId, user.UserId, "Riley Example");
        await RenameAsync(tenantId, rep, "Avery Fictional");
        var (visit, customer, _, _) = await WalkInOkAsync(user, a, salespersonId: rep);
        Assert.True(await CalledAsync(user, visit));
        _api.Time.Advance(TimeSpan.FromSeconds(1));
        await HandedToAsync(user, visit, "me", rep);
        _api.Time.Advance(TimeSpan.FromSeconds(1));
        var typed = $"The visit was handed to {{user:{rep}}}.";
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/activities",
            new { kind = "Note", outcome = "visit_handed_over", body = typed, customerId = customer }), HttpStatusCode.Created);

        async Task<List<string?>> BodiesAsync(string path, string member) =>
            [.. (await JsonAsync(await user.Client.GetAsync(path), HttpStatusCode.OK)).GetProperty(member).EnumerateArray()
                .Where(i => i.GetProperty("kind").GetString() == "Note").Select(i => i.GetProperty("body").GetString())];
        async Task ReadsAsync(string repName)
        {
            string?[] expected = [typed, $"The visit was handed from {repName} to Riley Example.", $"Riley Example asked {repName} to come back to the customer."];
            Assert.Equal(expected, await BodiesAsync($"/api/customers/{customer}/timeline", "items"));
            Assert.Equal(expected, await BodiesAsync($"/api/customers/{customer}", "activities"));
        }

        await ReadsAsync("Avery Fictional");
        await TestPeople.BreakAsync(Sql, tenantId, rep);
        await ReadsAsync("Name unavailable");
        Assert.DoesNotContain(await NotesAsync(tenantId), n => n.Body!.Contains("Riley", StringComparison.Ordinal) || n.Body.Contains("Avery", StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("Riley", StringComparison.Ordinal) || e.AllText.Contains("Avery", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- people data encryption, Task 5

    /// <summary>
    /// Three salespeople: two named by their encrypted names, one whose values do not decrypt ("Name
    /// unavailable"). The up
    /// queue and the board name them through the people directory.
    /// </summary>
    [Fact]
    public async Task Dashboard_showroom_and_up_queue_name_people_through_the_directory()
    {
        var (user, tenantId, a, _) = await SetupAsync();
        var converted = await RepAsync(tenantId, Sales, a);
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, tenantId, converted, $"rita.{Guid.NewGuid():N}@example.test", "Rita Converted");
        var broken = await RepAsync(tenantId, Sales, a);
        await TestPeople.BreakAsync(Sql, tenantId, broken);
        var plain = await TestPeople.AddAsync(Sql, tenantId, $"pia.{Guid.NewGuid():N}@example.test", "Pia Plain", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, tenantId, plain, Sales, a);
        await SeedQueueAsync(tenantId, a, (converted, UpQueueStatus.Available), (broken, UpQueueStatus.Available), (plain, UpQueueStatus.Available));
        var expected = new Dictionary<Guid, string> { [converted] = "Rita Converted", [broken] = "Name unavailable", [plain] = "Pia Plain" };

        var queue = (await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/up-queue"), HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Equal([converted, broken, plain], queue.Select(q => q.GetProperty("userId").GetGuid()));
        Assert.All(queue, q => Assert.Equal(expected[q.GetProperty("userId").GetGuid()], q.GetProperty("displayName").GetString()));

        foreach (var _ in expected)
            await WalkInOkAsync(user, a);
        var board = (await JsonAsync(await user.Client.GetAsync($"/api/showroom/{a}/board"), HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Equal(3, board.Count);
        Assert.All(board, v => Assert.Equal(expected[v.GetProperty("salespersonId").GetGuid()], v.GetProperty("salespersonName").GetString()));
        var open = (await OpenVisitsAsync(user, a)).Visits;
        Assert.Equal(3, open.Count);
        Assert.All(open, v => Assert.Equal(expected[v.GetProperty("salespersonId").GetGuid()], v.GetProperty("salespersonName").GetString()));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("@example", StringComparison.OrdinalIgnoreCase)
            || e.AllText.Contains("Rita", StringComparison.Ordinal) || e.AllText.Contains("Pia", StringComparison.Ordinal));
    }
}
