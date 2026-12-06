using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Intake;

/// <summary>Who a new lead goes to: all null when no rule had an eligible member (the caller alerts managers).</summary>
public sealed record RouteResult(Guid? AssignedUserId, Guid? BdcUserId, Guid? RuleId);

/// <summary>
/// Fair round-robin lead routing over <see cref="LeadRoutingRule"/> (Plan 3 Task 6). Lead processing calls
/// <see cref="RouteAsync"/> inside its own transaction and stores the result on the lead.
/// <list type="bullet">
/// <item>Active, live rules of the rooftop whose match fields are null or equal the lead's are tried by <c>Priority</c> ascending.</item>
/// <item>Each candidate rule row is re-read <c>WITH (UPDLOCK, ROWLOCK)</c>: concurrent leads matching the same rule queue on that row
/// until the earlier transaction commits, then read its cursor, so two leads never take the same "next" member.</item>
/// <item>Eligible members: <c>TeamMember</c>s of the rule's team whose <c>User.Status</c> is <c>Active</c> and who hold
/// <c>lead.write</c> at the rule's rooftop (a <c>UserRooftopRole</c> there whose role grants it). Read straight from the tables,
/// never from the 60 s permission cache, so a disabled user or a revoked role stops receiving leads at once.</item>
/// <item>The pick is the first eligible member with <c>UserId &gt; LastAssignedUserId</c>, else (wrap, or no cursor yet) the first
/// eligible member. It is done in SQL, so "order" is SQL Server's <c>uniqueidentifier</c> order (bytes 10-15 first), not .NET's
/// <see cref="Guid.CompareTo(Guid)"/>; nothing on the C# side compares user ids. The cursor need not be eligible itself.</item>
/// <item>A rule with no eligible member is passed over (its lock is kept until the caller's transaction ends; harmless). When the
/// rule also assigns BDC, the same pick runs on <c>BdcTeamId</c> after <c>LastBdcUserId</c>; no eligible BDC user leaves
/// <see cref="RouteResult.BdcUserId"/> null and that cursor unchanged.</item>
/// </list>
/// The cursors are written with a plain UPDATE in the caller's transaction (not through the caller's change tracker, which is left
/// untouched). Throws when there is no current transaction: the lock would be released at once and routing would be unfair.
/// </summary>
public sealed class LeadRouter
{
    public const string RequiredPermission = "lead.write";

    public async Task<RouteResult> RouteAsync(
        PlatformDbContext db, Guid rooftopId, LeadSourceCategory category, LeadType type, Guid sourceId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("LeadRouter.RouteAsync must run inside the caller's transaction (the rule row lock is held until it ends).");

        var candidates = await db.Set<LeadRoutingRule>().AsNoTracking()
            .Where(r => r.RooftopId == rooftopId && r.IsActive
                        && (r.MatchCategory == null || r.MatchCategory == category)
                        && (r.MatchLeadType == null || r.MatchLeadType == type)
                        && (r.MatchLeadSourceId == null || r.MatchLeadSourceId == sourceId))
            .OrderBy(r => r.Priority).ThenBy(r => r.Id)
            .Select(r => r.Id)
            .ToListAsync(ct);

        foreach (var ruleId in candidates)
        {
            // Locks the row and reads its current (committed) cursors. Re-checks active/live: it may have changed since the list.
            var locked = (await db.Database.SqlQuery<LockedRule>($"""
                    SELECT TeamId, AlsoAssignBdc, BdcTeamId, LastAssignedUserId, LastBdcUserId
                    FROM crm.LeadRoutingRule WITH (UPDLOCK, ROWLOCK)
                    WHERE Id = {ruleId} AND IsActive = 1 AND IsDeleted = 0
                    """).ToListAsync(ct)).SingleOrDefault();
            if (locked is null)
                continue;

            var assigned = await NextEligibleAsync(db, locked.TeamId, rooftopId, locked.LastAssignedUserId, ct);
            if (assigned is null)
                continue;

            var bdc = locked is { AlsoAssignBdc: true, BdcTeamId: { } bdcTeam }
                ? await NextEligibleAsync(db, bdcTeam, rooftopId, locked.LastBdcUserId, ct)
                : null;

            if (bdc is { } bdcUser)
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE crm.LeadRoutingRule SET LastAssignedUserId = {assigned.Value}, LastBdcUserId = {bdcUser} WHERE Id = {ruleId}", ct);
            else
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE crm.LeadRoutingRule SET LastAssignedUserId = {assigned.Value} WHERE Id = {ruleId}", ct);

            return new RouteResult(assigned, bdc, ruleId);
        }

        return new RouteResult(null, null, null);
    }

    /// <summary>
    /// The first eligible member of <paramref name="teamId"/> after <paramref name="after"/> in SQL Server uniqueidentifier order,
    /// wrapping to the first eligible member; null when no member is eligible. RLS limits every table to the session's tenant; the
    /// joins also match TenantId so they use the (TenantId, …) keys. No cursor is sent as <see cref="Guid.Empty"/>, the smallest
    /// uniqueidentifier, so every member is "after" it (and the parameter is never an untyped NULL).
    /// </summary>
    private static async Task<Guid?> NextEligibleAsync(PlatformDbContext db, Guid teamId, Guid rooftopId, Guid? after, CancellationToken ct)
    {
        var active = nameof(UserStatus.Active);
        var picked = await db.Database.SqlQuery<Guid>($"""
            SELECT TOP (1) tm.UserId AS Value
            FROM platform.TeamMember AS tm
            JOIN platform.[User] AS u ON u.TenantId = tm.TenantId AND u.Id = tm.UserId
            WHERE tm.TeamId = {teamId}
              AND u.Status = {active}
              AND EXISTS (
                  SELECT 1
                  FROM platform.UserRooftopRole AS urr
                  JOIN platform.RolePermission AS rp ON rp.TenantId = urr.TenantId AND rp.RoleId = urr.RoleId
                  JOIN platform.Permission AS p ON p.Id = rp.PermissionId
                  WHERE urr.TenantId = tm.TenantId AND urr.UserId = tm.UserId AND urr.RooftopId = {rooftopId}
                    AND p.Code = {RequiredPermission})
            ORDER BY CASE WHEN tm.UserId > {after ?? Guid.Empty} THEN 0 ELSE 1 END, tm.UserId
            """).ToListAsync(ct);
        return picked.Count == 0 ? null : picked[0];
    }

    private sealed record LockedRule(Guid TeamId, bool AlsoAssignBdc, Guid? BdcTeamId, Guid? LastAssignedUserId, Guid? LastBdcUserId);
}
