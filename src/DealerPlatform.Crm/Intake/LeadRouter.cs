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
/// <item>The pick is the first eligible member with <c>UserId &gt;</c> the rule's Sales cursor (<see cref="LeadRoutingCursor"/>), else
/// (wrap, or no cursor yet) the first
/// eligible member. It is done in SQL, so "order" is SQL Server's <c>uniqueidentifier</c> order (bytes 10-15 first), not .NET's
/// <see cref="Guid.CompareTo(Guid)"/>; nothing on the C# side compares user ids. The cursor need not be eligible itself.</item>
/// <item>A rule with no eligible member is passed over (its lock is kept until the caller's transaction ends; harmless). When the
/// rule also assigns BDC, the same pick runs on <c>BdcTeamId</c> after the Bdc cursor; no eligible BDC user leaves
/// <see cref="RouteResult.BdcUserId"/> null and that cursor unchanged.</item>
/// </list>
/// The cursors (ruling R22: <c>crm.LeadRoutingCursor</c>, not the rule row, so routing never changes the rule's ETag) are read after the
/// rule lock and upserted with plain SQL in the caller's transaction (insert-if-absent on the first pick; the caller's change tracker
/// is left untouched). Throws when there is no current transaction: the lock would be released at once and routing would be unfair.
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
            // Locks the rule row (nothing writes it during routing; the lock only serialises picks on this rule) and re-checks
            // active/live, which may have changed since the list.
            var locked = (await db.Database.SqlQuery<LockedRule>($"""
                    SELECT TeamId, AlsoAssignBdc, BdcTeamId
                    FROM crm.LeadRoutingRule WITH (UPDLOCK, ROWLOCK)
                    WHERE Id = {ruleId} AND IsActive = 1 AND IsDeleted = 0
                    """).ToListAsync(ct)).SingleOrDefault();
            if (locked is null)
                continue;

            // Read under the rule lock: every writer of this rule's cursors holds that lock, so these are current.
            var cursors = await db.Set<LeadRoutingCursor>().AsNoTracking()
                .Where(c => c.RuleId == ruleId)
                .Select(c => new { c.Kind, c.LastUserId })
                .ToDictionaryAsync(c => c.Kind, c => (Guid?)c.LastUserId, ct);

            var assigned = await NextEligibleAsync(db, locked.TeamId, rooftopId, cursors.GetValueOrDefault(RoutingCursorKind.Sales), ct);
            if (assigned is not { } salesUser)
                continue;

            var bdc = locked is { AlsoAssignBdc: true, BdcTeamId: { } bdcTeam }
                ? await NextEligibleAsync(db, bdcTeam, rooftopId, cursors.GetValueOrDefault(RoutingCursorKind.Bdc), ct)
                : null;

            await SaveCursorAsync(db, ruleId, RoutingCursorKind.Sales, salesUser, ct);
            if (bdc is { } bdcUser)
                await SaveCursorAsync(db, ruleId, RoutingCursorKind.Bdc, bdcUser, ct);

            return new RouteResult(salesUser, bdc, ruleId);
        }

        return new RouteResult(null, null, null);
    }

    /// <summary>
    /// True when <paramref name="userId"/> is an <c>Active</c> user of the context's tenant holding <see cref="RequiredPermission"/> at
    /// <paramref name="rooftopId"/> (a <c>UserRooftopRole</c> there whose role grants it). The same predicate routing uses for team
    /// members, read straight from the tables (never the 60 s permission cache), so manual assignment cannot name someone routing would
    /// skip. RLS limits every table to the session's tenant.
    /// </summary>
    public static Task<bool> IsEligibleAsync(PlatformDbContext db, Guid userId, Guid rooftopId, CancellationToken ct) =>
        IsEligibleAsync(db, userId, rooftopId, RequiredPermission, ct);

    /// <summary>
    /// The same check for another permission (Task 15: an appointment's user must hold <c>appointment.write</c> at its rooftop): an
    /// <c>Active</c> user of the context's tenant with a role at <paramref name="rooftopId"/> granting <paramref name="permission"/>.
    /// </summary>
    public static async Task<bool> IsEligibleAsync(PlatformDbContext db, Guid userId, Guid rooftopId, string permission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return await Eligible(db, rooftopId, permission).AnyAsync(id => id == userId, ct);
    }

    /// <summary>
    /// Every user <see cref="IsEligibleAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/> accepts at <paramref name="rooftopId"/>
    /// (CRM daily work Task 4, the people a lead there can be assigned to): <c>Active</c> users of the context's tenant holding
    /// <see cref="RequiredPermission"/> at the rooftop, read straight from the tables in one statement, each once (a person with two roles
    /// granting it appears once). The same predicate as <see cref="IsEligibleAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/>
    /// (<see cref="Eligible"/>), so a person listed here is one the assign operations accept. Unordered (the caller orders by name).
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> EligibleUsersAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await Eligible(db, rooftopId, RequiredPermission).ToListAsync(ct);
    }

    /// <summary>
    /// The one eligibility predicate (<see cref="IsEligibleAsync(PlatformDbContext, Guid, Guid, string, CancellationToken)"/> and
    /// <see cref="EligibleUsersAsync"/>): the ids of <c>Active</c> users of the context's tenant with a <c>UserRooftopRole</c> at
    /// <paramref name="rooftopId"/> whose role grants <paramref name="permission"/>. Read from the tables, never the 60 s permission cache;
    /// RLS limits every table to the session's tenant. Each user once.
    /// </summary>
    private static IQueryable<Guid> Eligible(PlatformDbContext db, Guid rooftopId, string permission)
    {
        var active = nameof(UserStatus.Active);
        return db.Database.SqlQuery<Guid>($"""
            SELECT u.Id AS Value
            FROM platform.[User] AS u
            WHERE u.Status = {active}
              AND EXISTS (
                  SELECT 1
                  FROM platform.UserRooftopRole AS urr
                  JOIN platform.RolePermission AS rp ON rp.TenantId = urr.TenantId AND rp.RoleId = urr.RoleId
                  JOIN platform.Permission AS p ON p.Id = rp.PermissionId
                  WHERE urr.TenantId = u.TenantId AND urr.UserId = u.Id AND urr.RooftopId = {rooftopId}
                    AND p.Code = {permission})
            """);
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

    /// <summary>
    /// Upserts the rule's cursor of <paramref name="kind"/>: UPDATE, else INSERT. Safe without MERGE/HOLDLOCK because the caller holds
    /// the rule row's UPDLOCK and every cursor writer takes it first; the (TenantId, RuleId, Kind) unique key backs this up. Plain SQL,
    /// so the caller's change tracker is untouched; the audit columns are stamped as <c>PlatformDbContext</c> would.
    /// </summary>
    private static async Task SaveCursorAsync(PlatformDbContext db, Guid ruleId, RoutingCursorKind kind, Guid userId, CancellationToken ct)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Routing needs a tenant context.");
        var actor = db.Tenant.UserId;
        var kindText = kind.ToString();
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE crm.LeadRoutingCursor SET LastUserId = {userId}, UpdatedAt = {now}, UpdatedBy = {actor}
            WHERE TenantId = {tenantId} AND RuleId = {ruleId} AND Kind = {kindText};
            IF @@ROWCOUNT = 0
                INSERT crm.LeadRoutingCursor (Id, TenantId, RuleId, Kind, LastUserId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {ruleId}, {kindText}, {userId}, {now}, {now}, {actor}, {actor});
            """, ct);
    }

    private sealed record LockedRule(Guid TeamId, bool AlsoAssignBdc, Guid? BdcTeamId);
}
