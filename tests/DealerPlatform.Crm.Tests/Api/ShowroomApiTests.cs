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
