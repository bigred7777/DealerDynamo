using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Api;

[Collection("platform")]
public sealed class RoutingRuleApiTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string Conflict = "https://dealer-platform/errors/conflict";
    private const string Path = "/api/crm/routing-rules";

    private static readonly string[] Configure = ["crm.configure"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(SignedInUser User, Guid TenantId, Guid RooftopA, Guid RooftopB)> ConfiguratorAtAAsync(string[]? permissions = null)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? Configure, a);
        return (user, tenantId, a, b);
    }

    private async Task<Guid> TeamAsync(Guid tenantId, Guid? rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var team = new Team { TenantId = tenantId, Name = "Team " + Guid.NewGuid().ToString("N")[..8], RooftopId = rooftopId };
        db.Add(team);
        await db.SaveChangesAsync();
        return team.Id;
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

    private static HttpRequestMessage Send(HttpMethod method, string uri, object? body, string? etag)
    {
        var request = new HttpRequestMessage(method, uri) { Content = body is null ? null : JsonContent.Create(body) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    [Fact]
    public async Task Crud_with_if_match_and_paging()
    {
        var (user, tenantId, a, _) = await ConfiguratorAtAAsync();
        var team = await TeamAsync(tenantId, a);
        var bdcTeam = await TeamAsync(tenantId, null);
        Guid source;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var s = new LeadSource { TenantId = tenantId, Name = "Web", Category = LeadSourceCategory.Internet };
            db.Add(s);
            await db.SaveChangesAsync();
            source = s.Id;
        }

        var created = await JsonAsync(await user.Client.PostAsJsonAsync(Path, new
        {
            rooftopId = a, priority = 10, matchCategory = "Internet", matchLeadType = "Sales", matchLeadSourceId = source,
            teamId = team, alsoAssignBdc = true, bdcTeamId = bdcTeam,
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await JsonAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 20, teamId = team }), HttpStatusCode.Created);

        var get = await user.Client.GetAsync($"{Path}/{id}");
        var rule = await JsonAsync(get, HttpStatusCode.OK);
        Assert.Equal(a, rule.GetProperty("rooftopId").GetGuid());
        Assert.Equal(10, rule.GetProperty("priority").GetInt32());
        Assert.Equal("Internet", rule.GetProperty("matchCategory").GetString());
        Assert.Equal("Sales", rule.GetProperty("matchLeadType").GetString());
        Assert.Equal(source, rule.GetProperty("matchLeadSourceId").GetGuid());
        Assert.Equal(team, rule.GetProperty("teamId").GetGuid());
        Assert.True(rule.GetProperty("alsoAssignBdc").GetBoolean());
        Assert.Equal(bdcTeam, rule.GetProperty("bdcTeamId").GetGuid());
        Assert.True(rule.GetProperty("isActive").GetBoolean());
        var etag = get.Headers.ETag!.Tag;

        var page = await JsonAsync(await user.Client.GetAsync($"{Path}?rooftopId={a}&page=1&pageSize=1"), HttpStatusCode.OK);
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(id, page.GetProperty("items")[0].GetProperty("id").GetGuid());
        await ProblemAsync(await user.Client.GetAsync($"{Path}?pageSize=101"), HttpStatusCode.BadRequest, ValidationFailed);

        var update = new { priority = 5, matchCategory = (string?)null, matchLeadType = "Service", teamId = team, alsoAssignBdc = false, isActive = false };
        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", update, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", update, "\"AAAAAAAAAAA=\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        var put = await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", update, etag));
        await JsonAsync(put, HttpStatusCode.NoContent);
        var newEtag = put.Headers.ETag!.Tag;
        Assert.NotEqual(etag, newEtag);
        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", update, etag)), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        rule = await JsonAsync(await user.Client.GetAsync($"{Path}/{id}"), HttpStatusCode.OK);
        Assert.Equal(5, rule.GetProperty("priority").GetInt32());
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("matchCategory").ValueKind);
        Assert.Equal("Service", rule.GetProperty("matchLeadType").GetString());
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("matchLeadSourceId").ValueKind);
        Assert.False(rule.GetProperty("isActive").GetBoolean());

        // A second live rule may not take the same priority at the rooftop.
        await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 20, teamId = team }), HttpStatusCode.Conflict, Conflict);

        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Delete, $"{Path}/{id}", null, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await JsonAsync(await user.Client.SendAsync(Send(HttpMethod.Delete, $"{Path}/{id}", null, newEtag)), HttpStatusCode.NoContent);
        await ProblemAsync(await user.Client.GetAsync($"{Path}/{id}"), HttpStatusCode.NotFound, NotFound);
        // Soft-deleted: its priority is free again.
        await JsonAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 5, teamId = team }), HttpStatusCode.Created);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.True(await db.Set<LeadRoutingRule>().IgnoreQueryFilters().Where(r => r.Id == id).Select(r => r.IsDeleted).SingleAsync());
    }

    [Fact]
    public async Task Team_must_be_tenant_wide_or_at_the_rule_rooftop()
    {
        var (user, tenantId, a, b) = await ConfiguratorAtAAsync();
        var teamAtB = await TeamAsync(tenantId, b);
        var teamAtA = await TeamAsync(tenantId, a);
        var (otherTenant, _, _) = await CrmTestData.TenantAsync(Sql);
        var foreignTeam = await TeamAsync(otherTenant, null);

        var problem = await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = teamAtB }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("teamId", out _));
        problem = await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = teamAtA, alsoAssignBdc = true, bdcTeamId = teamAtB }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("bdcTeamId", out _));
        problem = await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = teamAtA, alsoAssignBdc = true }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("bdcTeamId", out _));
        // Another tenant's team is invisible (RLS): the same 400 as a team that does not exist.
        problem = await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = foreignTeam }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("teamId", out _));
        problem = await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = teamAtA, matchCategory = "Carrier pigeon", matchLeadSourceId = Guid.NewGuid() }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("matchCategory", out _));
        Assert.True(problem.GetProperty("errors").TryGetProperty("matchLeadSourceId", out _));

        var created = await JsonAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = teamAtA }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var etag = (await user.Client.GetAsync($"{Path}/{id}")).Headers.ETag!.Tag;
        problem = await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", new { priority = 1, teamId = teamAtB }, etag)), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("teamId", out _));
    }

    [Fact]
    public async Task Rooftop_outside_scope_is_404()
    {
        var (user, tenantId, a, b) = await ConfiguratorAtAAsync();
        var team = await TeamAsync(tenantId, null);
        Guid atB;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var rule = new LeadRoutingRule { TenantId = tenantId, RooftopId = b, Priority = 1, TeamId = team, IsActive = true };
            db.Add(rule);
            await db.SaveChangesAsync();
            atB = rule.Id;
        }

        await JsonAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = team }), HttpStatusCode.Created);

        await ProblemAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = b, priority = 2, teamId = team }), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.GetAsync($"{Path}/{atB}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.GetAsync($"{Path}?rooftopId={b}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{atB}", new { priority = 3, teamId = team }, "\"AAAAAAAAAAA=\"")), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await user.Client.SendAsync(Send(HttpMethod.Delete, $"{Path}/{atB}", null, "\"AAAAAAAAAAA=\"")), HttpStatusCode.NotFound, NotFound);

        // The unfiltered list shows only the rooftops in scope.
        var list = await JsonAsync(await user.Client.GetAsync(Path), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.All(list.GetProperty("items").EnumerateArray(), item => Assert.Equal(a, item.GetProperty("rooftopId").GetGuid()));
    }

    /// <summary>R22: the round-robin cursors live in crm.LeadRoutingCursor, so routing leads never invalidates an admin's ETag.</summary>
    [Fact]
    public async Task Routing_does_not_change_rule_etag()
    {
        var (user, tenantId, a, _) = await ConfiguratorAtAAsync();
        var reps = new List<Guid>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            for (var i = 0; i < 2; i++)
            {
                var rep = new User { TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = "Rep", Status = UserStatus.Active };
                db.Add(rep);
                reps.Add(rep.Id);
            }

            await db.SaveChangesAsync();
        }

        foreach (var rep in reps)
            await CrmTestData.GrantAsync(Sql, tenantId, rep, ["lead.write"], a);
        var team = await TeamAsync(tenantId, a);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var rep in reps)
                db.Add(new TeamMember { TenantId = tenantId, TeamId = team, UserId = rep });
            await db.SaveChangesAsync();
        }

        var id = (await JsonAsync(await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = team, alsoAssignBdc = true, bdcTeamId = team }),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var etag = (await user.Client.GetAsync($"{Path}/{id}")).Headers.ETag!.Tag;

        var router = new DealerPlatform.Crm.Intake.LeadRouter();
        var picks = new List<Guid?>();
        for (var i = 0; i < 3; i++)
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            var routed = await router.RouteAsync(db, a, LeadSourceCategory.Internet, LeadType.Sales, Guid.NewGuid(), default);
            await tx.CommitAsync();
            Assert.Equal(id, routed.RuleId);
            Assert.NotNull(routed.BdcUserId);
            picks.Add(routed.AssignedUserId);
        }

        Assert.Equal(2, picks.Distinct().Count());

        // The cursors are still visible on the rule (read-only, joined from the cursor table)...
        var get = await user.Client.GetAsync($"{Path}/{id}");
        var rule = await JsonAsync(get, HttpStatusCode.OK);
        Assert.Equal(picks[2], rule.GetProperty("lastAssignedUserId").GetGuid());
        Assert.NotEqual(JsonValueKind.Null, rule.GetProperty("lastBdcUserId").ValueKind);
        Assert.Equal(etag, get.Headers.ETag!.Tag);

        // ...and the ETag read before routing still updates the rule. (This API answers a successful PUT 204.)
        var put = await user.Client.SendAsync(Send(HttpMethod.Put, $"{Path}/{id}", new { priority = 2, teamId = team }, etag));
        await JsonAsync(put, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Requires_crm_configure()
    {
        var (user, tenantId, a, _) = await ConfiguratorAtAAsync(["lead.write", "lead.read"]);
        var team = await TeamAsync(tenantId, a);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsJsonAsync(Path, new { rooftopId = a, priority = 1, teamId = team })).StatusCode);
    }
}
