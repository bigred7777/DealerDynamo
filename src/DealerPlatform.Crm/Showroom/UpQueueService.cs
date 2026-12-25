using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Showroom;

/// <summary>One member of a rooftop's up queue as the API shows it.</summary>
/// <param name="CanTakeCustomers">
/// Whether a walk-in may go to this member: <see cref="LeadRouter.IsEligibleAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/> (active,
/// holding <c>lead.write</c> at the rooftop). Says nothing about <c>Status</c>: an unnamed walk-in goes to the first member who is
/// <c>Available</c> and can take customers.
/// </param>
public sealed record UpQueueEntry(Guid UserId, string DisplayName, int Position, string Status, bool CanTakeCustomers);

/// <summary>Which way <see cref="UpQueueService.MoveAsync"/> moves a member: <see cref="Up"/> is towards the front (position 1).</summary>
public enum MoveDirection
{
    Up,
    Down,
}

/// <summary>
/// The salesperson up queue of a rooftop (Plan 3 Task 14). Scoped: works on the request's <see cref="PlatformDbContext"/>; callers
/// have checked the permission and the rooftop scope. The lowest <c>Position</c> is next up; positions stay contiguous from 1.
/// <para>
/// <b>Locking.</b> Every change runs in one transaction (<see cref="LeadTransaction.RunAsync{T}"/>, which retries a deadlock victim)
/// that first locks the rooftop's queue rows with <c>UPDLOCK, HOLDLOCK</c> (<see cref="LockAsync"/>): the key-range locks also block a
/// concurrent join's insert, so two changes of one rooftop's queue take turns and each sees the other's result. Anything that also
/// touches customer, opportunity, lead or visit rows (<see cref="ShowroomService"/>) takes this lock FIRST, then the rest.
/// </para>
/// <para>
/// Each change enqueues <c>crm.upqueue.changed {rooftopId}</c>. Leaving soft-deletes the member's row (the unique index on
/// (TenantId, RooftopId, UserId) is filtered on <c>IsDeleted = 0</c>, so re-joining inserts a new row). Never logs personal data.
/// </para>
/// </summary>
public sealed class UpQueueService(PlatformDbContext db, PeopleDirectory people)
{
    /// <summary>
    /// The rooftop's queue in order, with each member's display name through the people directory (one read for the queue;
    /// <see cref="PeopleDirectory.UnavailableName"/> for a name that does not decrypt). While the key-encryption key cannot be reached (past
    /// the key cache) this answers 503 through the global handler. A change reads its members' names before it opens its transaction (final re-review
    /// N4: no key-vault round trip under the queue lock) and checks them again, from the cache, before it commits (final review C M4), so the
    /// answer after a change comes from the context's cache and a key outage refuses the change instead of answering 503 after it.
    /// Who can take customers is one more read for the whole queue (<see cref="LeadRouter.EligibleUsersAsync"/>, the predicate the walk-in uses).
    /// It is for display only: a walk-in checks again for itself, under the queue lock.
    /// </summary>
    public async Task<IReadOnlyList<UpQueueEntry>> ListAsync(Guid rooftopId, CancellationToken ct)
    {
        var rows = await db.Set<UpQueue>().AsNoTracking().Where(q => q.RooftopId == rooftopId)
            .OrderBy(q => q.Position).ThenBy(q => q.UserId).Select(q => new { q.UserId, q.Position, q.Status }).ToListAsync(ct);
        if (rows.Count == 0)
            return [];
        var names = await people.NamesOfAsync(db, [.. rows.Select(r => r.UserId).Distinct()], ct);
        var eligible = (await LeadRouter.EligibleUsersAsync(db, rooftopId, ct)).ToHashSet();
        // A member who is not a person of the dealership is left out, as the former join to platform.User did.
        return [.. rows.Where(r => names.ContainsKey(r.UserId))
            .Select(r => new UpQueueEntry(r.UserId, names[r.UserId], r.Position, r.Status.ToString(), eligible.Contains(r.UserId)))];
    }

    /// <summary>
    /// Adds <paramref name="userId"/> at the bottom: <c>WithCustomer</c> while they have an open visit at the rooftop, else <c>Available</c>.
    /// </summary>
    public Task<ShowroomResult> JoinAsync(Guid rooftopId, Guid userId, CancellationToken ct) =>
        ChangeAsync(rooftopId, userId, async queue =>
        {
            if (queue.Any(q => q.UserId == userId))
                throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.AlreadyInQueue));
            var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The up queue needs a tenant context.");
            var status = await HasOpenVisitAsync(db, rooftopId, userId, null, ct) ? UpQueueStatus.WithCustomer : UpQueueStatus.Available;
            db.Add(new UpQueue { TenantId = tenantId, RooftopId = rooftopId, UserId = userId, Position = queue.Count + 1, Status = status });
        }, ct);

    /// <summary>
    /// Removes <paramref name="userId"/> (soft delete) and closes the gap: a member leaving, or a manager removing someone (for
    /// example a salesperson who was disabled or lost <c>lead.write</c> while in the queue). <see cref="ShowroomOutcome.NotInQueue"/>
    /// for a non-member.
    /// </summary>
    public Task<ShowroomResult> RemoveAsync(Guid rooftopId, Guid userId, CancellationToken ct) => LeaveAsync(rooftopId, userId, ct);

    /// <summary>Removes <paramref name="userId"/> (soft delete) and closes the gap.</summary>
    public Task<ShowroomResult> LeaveAsync(Guid rooftopId, Guid userId, CancellationToken ct) =>
        ChangeAsync(rooftopId, queue =>
        {
            var member = Member(queue, userId);
            db.Remove(member);
            queue.Remove(member);
            Renumber(queue);
            return Task.CompletedTask;
        }, ct);

    /// <summary>Marks <paramref name="userId"/> <c>Away</c> (skipped by walk-ins); the position is kept.</summary>
    public Task<ShowroomResult> AwayAsync(Guid rooftopId, Guid userId, CancellationToken ct) =>
        ChangeAsync(rooftopId, queue =>
        {
            Member(queue, userId).Status = UpQueueStatus.Away;
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// Brings <paramref name="userId"/> back from <c>Away</c>: <c>WithCustomer</c> while they still have an open visit at the rooftop,
    /// else <c>Available</c>. The position is kept. Someone not <c>Away</c> is left as they are.
    /// </summary>
    public Task<ShowroomResult> BackAsync(Guid rooftopId, Guid userId, CancellationToken ct) =>
        ChangeAsync(rooftopId, async queue =>
        {
            var member = Member(queue, userId);
            if (member.Status != UpQueueStatus.Away)
                return;
            member.Status = await HasOpenVisitAsync(db, rooftopId, userId, null, ct) ? UpQueueStatus.WithCustomer : UpQueueStatus.Available;
        }, ct);

    /// <summary>Puts the queue in the order of <paramref name="userIds"/>, which must list exactly the current members, each once (400 otherwise).</summary>
    public Task<ShowroomResult> ReorderAsync(Guid rooftopId, IReadOnlyList<Guid> userIds, CancellationToken ct) =>
        ChangeAsync(rooftopId, queue =>
        {
            if (userIds.Count != queue.Count || userIds.Distinct().Count() != userIds.Count || !queue.All(q => userIds.Contains(q.UserId)))
                throw new ShowroomAbort(ShowroomResult.Invalid("userIds", "Must list exactly the current members of the up queue, each once."));
            var order = userIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            queue.Sort((x, y) => order[x.UserId].CompareTo(order[y.UserId]));
            Renumber(queue);
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// Swaps <paramref name="userId"/> with <paramref name="passingUserId"/>, the neighbour the caller saw in <paramref name="direction"/>
    /// (whatever that member's status), only while they are still neighbours that way in the queue as it is under the lock. Otherwise, a member
    /// at that end included, nothing changes, no event is enqueued and the answer is <see cref="ShowroomOutcome.QueueChanged"/>: a press made
    /// from an out-of-date screen can neither undo a walk-in nor jump someone unseen. <see cref="ShowroomOutcome.NotInQueue"/> for a non-member.
    /// </summary>
    public Task<ShowroomResult> MoveAsync(Guid rooftopId, Guid userId, MoveDirection direction, Guid passingUserId, CancellationToken ct) =>
        ChangeAsync(rooftopId, queue =>
        {
            var from = queue.IndexOf(Member(queue, userId));
            var to = direction == MoveDirection.Up ? from - 1 : from + 1;
            if (to < 0 || to >= queue.Count || queue[to].UserId != passingUserId)
                throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.QueueChanged));
            (queue[from], queue[to]) = (queue[to], queue[from]);
            Renumber(queue);
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// The rooftop's live queue rows, in order, tracked and locked (<c>UPDLOCK, HOLDLOCK</c>) until the caller's transaction ends.
    /// Must be the first lock a showroom transaction takes. <c>FORCESEEK</c> on <c>IX_UpQueue_TenantId_RooftopId</c>: left to itself the
    /// optimizer seeks the clustered (TenantId, Id) key on TenantId alone and range-locks every rooftop's queue of the tenant (checked
    /// in the actual plan, fix round 1), so a walk-in at one rooftop waited on another's. The forced seek locks this rooftop's key range only
    /// (still covering a concurrent join's insert there).
    /// </summary>
    internal static async Task<List<UpQueue>> LockAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The up queue needs a tenant context.");
        return await db.Set<UpQueue>()
            .FromSql($"""
                SELECT * FROM crm.UpQueue WITH (UPDLOCK, HOLDLOCK, FORCESEEK (IX_UpQueue_TenantId_RooftopId (TenantId, RooftopId)))
                WHERE TenantId = {tenantId} AND RooftopId = {rooftopId}
                """)
            .OrderBy(q => q.Position).ThenBy(q => q.CreatedAt).ThenBy(q => q.Id)
            .ToListAsync(ct);
    }

    /// <summary>Moves <paramref name="member"/> to the bottom of <paramref name="queue"/> and renumbers.</summary>
    internal static void MoveToBottom(List<UpQueue> queue, UpQueue member)
    {
        queue.Remove(member);
        queue.Add(member);
        Renumber(queue);
    }

    /// <summary>Whether <paramref name="userId"/> has a visit at the rooftop with no <c>DepartedAt</c> (other than <paramref name="except"/>).</summary>
    internal static Task<bool> HasOpenVisitAsync(PlatformDbContext db, Guid rooftopId, Guid userId, Guid? except, CancellationToken ct) =>
        OpenVisitsOf(db, rooftopId, userId, except).AnyAsync(ct);

    /// <summary>
    /// The open visits <see cref="HasOpenVisitAsync"/> asks for. Read under the queue lock, where every walk-in at the rooftop would wait for a
    /// slow read, so only the rooftop's open visits are looked at (<see cref="ShowroomService.OpenVisitsAt"/>), never its history.
    /// </summary>
    internal static IQueryable<ShowroomVisit> OpenVisitsOf(PlatformDbContext db, Guid rooftopId, Guid userId, Guid? except) =>
        ShowroomService.OpenVisitsAt(db, rooftopId).Where(v => v.SalespersonId == userId && (except == null || v.Id != except));

    internal static void EnqueueChanged(PlatformDbContext db, Guid rooftopId) =>
        db.Outbox.Enqueue(ShowroomEvents.UpQueueChanged, new UpQueueChangedEvent(rooftopId), rooftopId);

    /// <summary>Positions 1..n in list order (only rows whose position changes are updated).</summary>
    private static void Renumber(List<UpQueue> queue)
    {
        for (var i = 0; i < queue.Count; i++)
        {
            if (queue[i].Position != i + 1)
                queue[i].Position = i + 1;
        }
    }

    private static UpQueue Member(List<UpQueue> queue, Guid userId) =>
        queue.FirstOrDefault(q => q.UserId == userId) ?? throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.NotInQueue));

    /// <summary>Locks the queue, applies <paramref name="change"/>, enqueues <c>crm.upqueue.changed</c> when anything changed, commits.</summary>
    private Task<ShowroomResult> ChangeAsync(Guid rooftopId, Func<List<UpQueue>, Task> change, CancellationToken ct) =>
        ChangeAsync(rooftopId, null, change, ct);

    /// <summary>
    /// Locks the queue, applies <paramref name="change"/>, enqueues <c>crm.upqueue.changed</c> when anything changed, commits.
    /// <paramref name="joining"/>: the person a join adds (their name is read before the transaction too).
    /// </summary>
    private async Task<ShowroomResult> ChangeAsync(Guid rooftopId, Guid? joining, Func<List<UpQueue>, Task> change, CancellationToken ct)
    {
        // Final re-review N4: the names the answer shows are read BEFORE the transaction, without a lock (names only, cached in this context), so
        // a key-vault round trip (a data key not cached) never happens while the queue's UPDLOCK, HOLDLOCK is held. A key-encryption key that
        // cannot be reached fails the change here, before anything is written.
        var current = await db.Set<UpQueue>().AsNoTracking().Where(q => q.RooftopId == rooftopId).Select(q => q.UserId).ToListAsync(ct);
        var named = current.Concat(joining is { } j ? [j] : []).Distinct().ToList();
        if (named.Count > 0)
            await people.NamesOfAsync(db, named, ct);
        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                var queue = await LockAsync(db, rooftopId, token);
                await change(queue);
                if (db.ChangeTracker.Entries<UpQueue>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
                    EnqueueChanged(db, rooftopId);
                // Final review C M4: the names the answer shows, read before the commit (names only; cached in this context, read above before
                // the transaction, so this is a cache hit unless the queue changed in between: then one read). A key-encryption key that cannot
                // be reached fails the change here, rolled back, instead of answering 503 after it committed.
                var members = queue.Select(q => q.UserId)
                    .Concat(db.ChangeTracker.Entries<UpQueue>().Where(e => e.State == EntityState.Added).Select(e => e.Entity.UserId))
                    .Distinct().ToList();
                if (members.Count > 0)
                    await people.NamesOfAsync(db, members, token);
                return ShowroomResult.Ok;
            }, ct);
        }
        catch (ShowroomAbort abort)
        {
            return abort.Result;
        }
    }
}
