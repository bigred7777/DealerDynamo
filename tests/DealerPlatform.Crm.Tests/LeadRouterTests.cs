using System.Buffers.Binary;
using System.Data.SqlTypes;
using System.Security.Cryptography;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests;

[Collection("platform")]
public sealed class LeadRouterTests(PlatformFixture platform)
{
    private static readonly string[] LeadWrite = ["lead.write"];
    private static readonly string[] LeadRead = ["lead.read"];

    private readonly LeadRouter _router = new();

    private SqlServerFixture Sql => platform.Sql;

    /// <summary>
    /// <paramref name="count"/> fresh ids whose SQL Server <c>uniqueidentifier</c> order is their index order while their .NET
    /// <see cref="Guid.CompareTo(Guid)"/> order is the reverse: SQL Server compares bytes 10-15 first (here a per-call random prefix
    /// then the index), .NET compares the first four bytes first (here count - index). A router that ordered members in C# would
    /// cycle them backwards.
    /// </summary>
    private static List<Guid> SqlOrderedIds(int count)
    {
        var salt = RandomNumberGenerator.GetBytes(11);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var bytes = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, count - i);
            salt.AsSpan(0, 6).CopyTo(bytes.AsSpan(4));
            salt.AsSpan(6, 5).CopyTo(bytes.AsSpan(10));
            bytes[15] = (byte)(i + 1);
            ids.Add(new Guid(bytes));
        }

        // The premise of the test, checked rather than assumed.
        Assert.Equal(ids, ids.OrderBy(g => new SqlGuid(g)).ToList());
        Assert.Equal(Enumerable.Reverse(ids).ToList(), ids.Order().ToList());
        return ids;
    }

    private async Task<List<Guid>> UsersAsync(Guid tenantId, int count, string[]? permissions, params Guid[] rooftops)
    {
        var ids = SqlOrderedIds(count);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var id in ids)
                db.Add(new User { Id = id, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = "Rep", Status = UserStatus.Active });
            await db.SaveChangesAsync();
        }

        if (permissions is not null)
            foreach (var id in ids)
                await CrmTestData.GrantAsync(Sql, tenantId, id, permissions, rooftops);
        return ids;
    }

    private async Task<Guid> TeamAsync(Guid tenantId, Guid? rooftopId, IEnumerable<Guid> members)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var team = new Team { TenantId = tenantId, Name = "Team " + Guid.NewGuid().ToString("N")[..8], RooftopId = rooftopId };
        db.Add(team);
        foreach (var member in members)
            db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = member });
        await db.SaveChangesAsync();
        return team.Id;
    }

    private async Task<Guid> SourceAsync(Guid tenantId, LeadSourceCategory category = LeadSourceCategory.Internet)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var source = new LeadSource { TenantId = tenantId, Name = "Src " + Guid.NewGuid().ToString("N")[..8], Category = category };
        db.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    private async Task<Guid> RuleAsync(Guid tenantId, Guid rooftopId, int priority, Guid teamId, Action<LeadRoutingRule>? configure = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var rule = new LeadRoutingRule { TenantId = tenantId, RooftopId = rooftopId, Priority = priority, TeamId = teamId, IsActive = true };
        configure?.Invoke(rule);
        db.Add(rule);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    private async Task SetStatusAsync(Guid tenantId, Guid userId, UserStatus status)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var user = await db.Set<User>().SingleAsync(u => u.Id == userId);
        user.Status = status;
        await db.SaveChangesAsync();
    }

    /// <summary>One lead's routing in its own transaction, committed.</summary>
    private async Task<RouteResult> RouteAsync(
        Guid tenantId, Guid rooftopId, Guid sourceId, LeadSourceCategory category = LeadSourceCategory.Internet, LeadType type = LeadType.Sales)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        var result = await _router.RouteAsync(db, rooftopId, category, type, sourceId, default);
        await tx.CommitAsync();
        return result;
    }

    /// <summary>The rule's round-robin cursor of <paramref name="kind"/> (R22: its own table), or null when none was written yet.</summary>
    private async Task<Guid?> CursorAsync(Guid tenantId, Guid ruleId, RoutingCursorKind kind)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<LeadRoutingCursor>().AsNoTracking()
            .Where(c => c.RuleId == ruleId && c.Kind == kind).Select(c => (Guid?)c.LastUserId).SingleOrDefaultAsync();
    }

    [Fact]
    public async Task Round_robin_cycles_members()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var reps = await UsersAsync(tenantId, 3, LeadWrite, a);
        var bdcs = await UsersAsync(tenantId, 2, LeadWrite, a);
        var team = await TeamAsync(tenantId, a, reps);
        var bdcTeam = await TeamAsync(tenantId, null, bdcs);
        var source = await SourceAsync(tenantId);
        var rule = await RuleAsync(tenantId, a, 1, team, r => { r.AlsoAssignBdc = true; r.BdcTeamId = bdcTeam; });

        var results = new List<RouteResult>();
        for (var i = 0; i < 7; i++)
            results.Add(await RouteAsync(tenantId, a, source));

        // UserId order as SQL Server sorts uniqueidentifier, wrapping; the BDC cursor moves independently.
        Assert.Equal([reps[0], reps[1], reps[2], reps[0], reps[1], reps[2], reps[0]], results.Select(r => r.AssignedUserId!.Value));
        Assert.Equal([bdcs[0], bdcs[1], bdcs[0], bdcs[1], bdcs[0], bdcs[1], bdcs[0]], results.Select(r => r.BdcUserId!.Value));
        Assert.All(results, r => Assert.Equal(rule, r.RuleId));

        Assert.Equal(reps[0], await CursorAsync(tenantId, rule, RoutingCursorKind.Sales));
        Assert.Equal(bdcs[0], await CursorAsync(tenantId, rule, RoutingCursorKind.Bdc));

        // Without AlsoAssignBdc no BDC user is picked and the BDC cursor stays put.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var row = await db.Set<LeadRoutingRule>().SingleAsync(r => r.Id == rule);
            row.AlsoAssignBdc = false;
            await db.SaveChangesAsync();
        }

        var noBdc = await RouteAsync(tenantId, a, source);
        Assert.Equal(new RouteResult(reps[1], null, rule), noBdc);
        Assert.Equal(bdcs[0], await CursorAsync(tenantId, rule, RoutingCursorKind.Bdc));
    }

    [Fact]
    public async Task Disabled_member_is_skipped()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var reps = await UsersAsync(tenantId, 4, LeadWrite, a);
        var team = await TeamAsync(tenantId, a, reps);
        var source = await SourceAsync(tenantId);
        var rule = await RuleAsync(tenantId, a, 1, team);

        Assert.Equal(reps[0], (await RouteAsync(tenantId, a, source)).AssignedUserId);

        // The next one is disabled (or merely invited): skipped.
        await SetStatusAsync(tenantId, reps[1], UserStatus.Disabled);
        await SetStatusAsync(tenantId, reps[2], UserStatus.Invited);
        Assert.Equal(reps[3], (await RouteAsync(tenantId, a, source)).AssignedUserId);

        // The last-assigned user is no longer eligible: the cursor still means "after them", wrapping.
        await SetStatusAsync(tenantId, reps[3], UserStatus.Disabled);
        Assert.Equal(reps[0], (await RouteAsync(tenantId, a, source)).AssignedUserId);

        // Last assigned is reps[0] and becomes ineligible while later users are eligible again: the first eligible after it.
        await SetStatusAsync(tenantId, reps[0], UserStatus.Disabled);
        await SetStatusAsync(tenantId, reps[2], UserStatus.Active);
        Assert.Equal(reps[2], (await RouteAsync(tenantId, a, source)).AssignedUserId);

        // Removed from the team: skipped as well.
        await SetStatusAsync(tenantId, reps[0], UserStatus.Active);
        await SetStatusAsync(tenantId, reps[3], UserStatus.Active);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Remove(await db.Set<TeamMember>().SingleAsync(m => m.TeamId == team && m.UserId == reps[3]));
            await db.SaveChangesAsync();
        }

        Assert.Equal(reps[0], (await RouteAsync(tenantId, a, source)).AssignedUserId);
        Assert.Equal(reps[0], await CursorAsync(tenantId, rule, RoutingCursorKind.Sales));
    }

    [Fact]
    public async Task Member_without_lead_write_at_rooftop_is_skipped()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var reps = await UsersAsync(tenantId, 4, null);
        await CrmTestData.GrantAsync(Sql, tenantId, reps[0], LeadWrite, a);
        await CrmTestData.GrantAsync(Sql, tenantId, reps[1], LeadWrite, b); // lead.write, but at the other rooftop
        await CrmTestData.GrantAsync(Sql, tenantId, reps[2], LeadRead, a);  // at this rooftop, but read only
        await CrmTestData.GrantAsync(Sql, tenantId, reps[3], LeadWrite, a);
        var team = await TeamAsync(tenantId, null, reps);
        var source = await SourceAsync(tenantId);
        await RuleAsync(tenantId, a, 1, team);

        var picks = new List<Guid?>();
        for (var i = 0; i < 4; i++)
            picks.Add((await RouteAsync(tenantId, a, source)).AssignedUserId);
        Assert.Equal([reps[0], reps[3], reps[0], reps[3]], picks);
    }

    [Fact]
    public async Task Rule_priority_and_match_fields()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var users = await UsersAsync(tenantId, 6, LeadWrite, a, b);
        var (x, y, z, w, v, bdc) = (users[0], users[1], users[2], users[3], users[4], users[5]);
        var s1 = await SourceAsync(tenantId);
        var s2 = await SourceAsync(tenantId);
        var empty = await TeamAsync(tenantId, a, []);
        var disabledOnly = await UsersAsync(tenantId, 1, LeadWrite, a);
        await SetStatusAsync(tenantId, disabledOnly[0], UserStatus.Disabled);
        var nobody = await TeamAsync(tenantId, a, disabledOnly);

        // Lower Priority wins. Inactive, deleted, other-rooftop and no-one-eligible rules never take the lead.
        var inactive = await RuleAsync(tenantId, a, -10, await TeamAsync(tenantId, a, [w]), r => r.IsActive = false);
        var deleted = await RuleAsync(tenantId, a, -9, await TeamAsync(tenantId, a, [w]));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Remove(await db.Set<LeadRoutingRule>().SingleAsync(r => r.Id == deleted)); // soft delete
            await db.SaveChangesAsync();
        }

        var otherRooftop = await RuleAsync(tenantId, b, -8, await TeamAsync(tenantId, b, [v]));
        var emptyTeam = await RuleAsync(tenantId, a, 0, empty, r => r.MatchCategory = LeadSourceCategory.Phone);
        var exact = await RuleAsync(tenantId, a, 1, await TeamAsync(tenantId, a, [x]), r =>
        {
            r.MatchCategory = LeadSourceCategory.Internet;
            r.MatchLeadType = LeadType.Sales;
            r.MatchLeadSourceId = s1;
            r.AlsoAssignBdc = true;
            r.BdcTeamId = nobody; // no eligible BDC user: the salesperson is still assigned
        });
        var internet = await RuleAsync(tenantId, a, 2, await TeamAsync(tenantId, a, [y]), r => r.MatchCategory = LeadSourceCategory.Internet);
        var service = await RuleAsync(tenantId, a, 3, await TeamAsync(tenantId, a, [bdc]), r => r.MatchLeadType = LeadType.Service);
        var catchAll = await RuleAsync(tenantId, a, 4, await TeamAsync(tenantId, a, [z]));

        Assert.Equal(new RouteResult(x, null, exact), await RouteAsync(tenantId, a, s1, LeadSourceCategory.Internet, LeadType.Sales));
        Assert.Equal(new RouteResult(y, null, internet), await RouteAsync(tenantId, a, s2, LeadSourceCategory.Internet, LeadType.Sales));
        Assert.Equal(new RouteResult(y, null, internet), await RouteAsync(tenantId, a, s1, LeadSourceCategory.Internet, LeadType.Service));
        Assert.Equal(new RouteResult(bdc, null, service), await RouteAsync(tenantId, a, s1, LeadSourceCategory.Event, LeadType.Service));
        // The Phone rule matches first but its team is empty: falls through to the catch-all.
        Assert.Equal(new RouteResult(z, null, catchAll), await RouteAsync(tenantId, a, s1, LeadSourceCategory.Phone, LeadType.Sales));
        Assert.Equal(new RouteResult(z, null, catchAll), await RouteAsync(tenantId, a, s2, LeadSourceCategory.Referral, LeadType.Parts));
        // Rooftop B has only its own rule.
        Assert.Equal(new RouteResult(v, null, otherRooftop), await RouteAsync(tenantId, b, s1, LeadSourceCategory.Internet, LeadType.Sales));

        Assert.Null(await CursorAsync(tenantId, emptyTeam, RoutingCursorKind.Sales));
        Assert.Null(await CursorAsync(tenantId, inactive, RoutingCursorKind.Sales));
        Assert.Null(await CursorAsync(tenantId, exact, RoutingCursorKind.Bdc));
    }

    [Fact]
    public async Task No_eligible_member_leaves_unassigned_and_alerts()
    {
        // The manager alert is raised by lead processing (Task 7) from these nulls; here: nothing is assigned, nothing moves.
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var reps = await UsersAsync(tenantId, 3, null);
        await SetStatusAsync(tenantId, reps[0], UserStatus.Disabled);
        await CrmTestData.GrantAsync(Sql, tenantId, reps[0], LeadWrite, a); // disabled
        await CrmTestData.GrantAsync(Sql, tenantId, reps[1], LeadWrite, b); // wrong rooftop
        // reps[2]: no role at all
        var team = await TeamAsync(tenantId, null, reps);
        var source = await SourceAsync(tenantId);
        var rule = await RuleAsync(tenantId, a, 1, team);

        Assert.Equal(new RouteResult(null, null, null), await RouteAsync(tenantId, a, source));
        Assert.Null(await CursorAsync(tenantId, rule, RoutingCursorKind.Sales));

        // A rooftop with no rule at all.
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.Equal(new RouteResult(null, null, null), await _router.RouteAsync(db, b, LeadSourceCategory.Internet, LeadType.Sales, source, default));
    }

    [Fact]
    public async Task Concurrent_leads_round_robin_fairly()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var reps = await UsersAsync(tenantId, 4, LeadWrite, a);
        var team = await TeamAsync(tenantId, a, reps);
        var source = await SourceAsync(tenantId);
        await RuleAsync(tenantId, a, 1, team);

        // Outside a transaction the row lock would be released at once: refused rather than silently unfair.
        await using (var bare = TenantScope.Create(Sql, tenantId))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _router.RouteAsync(bare, a, LeadSourceCategory.Internet, LeadType.Sales, source, default));

        // Eight leads at once, each in its own context, connection and transaction, holding the transaction open a little after
        // picking so that the others really contend for the rule row.
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            var result = await _router.RouteAsync(db, a, LeadSourceCategory.Internet, LeadType.Sales, source, default);
            await Task.Delay(50);
            await tx.CommitAsync();
            return result.AssignedUserId;
        })).ToList();
        start.Set();
        var picks = await Task.WhenAll(tasks);

        Assert.All(picks, p => Assert.NotNull(p));
        var counts = picks.GroupBy(p => p!.Value).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(reps.Order().ToList(), counts.Keys.Order().ToList());
        Assert.All(counts.Values, c => Assert.Equal(2, c));
    }
}
