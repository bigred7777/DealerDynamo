using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Showroom;

/// <summary>A walk-in to log. Exactly one of <see cref="CustomerId"/> and <see cref="NewCustomer"/> (the endpoint has checked the shapes).</summary>
/// <param name="ClientKey">The key the client sends again when it retries this walk-in; null: none, so a retry is judged as a new walk-in
/// (refused while the customer it logged is here; a second visit when it made a new customer it cannot match).</param>
public sealed record StartVisit(
    Guid RooftopId, Guid? CustomerId, NewCustomer? NewCustomer, UpType UpType, Guid? SalespersonId, Guid? OpportunityId, Guid? ClientKey);

/// <summary>One visit on a rooftop's showroom board, or among its open visits.</summary>
public sealed record BoardVisit(
    Guid Id, Guid CustomerId, string? CustomerName, Guid? OpportunityId, Guid? SalespersonId, string? SalespersonName, string UpType,
    DateTime ArrivedAt, DateTime? DepartedAt, string? Outcome);

/// <summary>A rooftop's open visits (<see cref="ShowroomService.OpenVisitsAsync"/>).</summary>
/// <param name="Visits">Oldest first, at most <see cref="ShowroomService.MaxOpenVisits"/>.</param>
/// <param name="More">Whether older open visits were left out.</param>
public sealed record OpenVisits(IReadOnlyList<BoardVisit> Visits, bool More);

/// <summary>
/// The showroom walk-in log (Plan 3 Task 14). Scoped: works on the request's <see cref="PlatformDbContext"/>; callers have checked the
/// permission code and the rooftop scope. Writes only <c>crm.*</c> and the outbox; never logs personal data; events carry ids only.
/// <para>
/// <b>Lock order</b> (every unit runs in <see cref="LeadTransaction.RunAsync{T}"/>, which retries a deadlock victim): the rooftop's
/// up-queue rows first (<see cref="UpQueueService.LockAsync"/>, <c>UPDLOCK, HOLDLOCK</c>), then the customer's contact points (new
/// customers, through <see cref="CustomerService.CreateFromMatchAsync"/>), the customer row, the opportunity, and the visit. A refused
/// walk-in (400 / 409) aborts the transaction, so nothing it wrote (contact points are written at once) is kept.
/// </para>
/// </summary>
public sealed class ShowroomService(
    PlatformDbContext db, OpportunityService opportunities, CustomerService customers, RooftopClock clock, TimeProvider time, PeopleDirectory directory)
{
    public const int MaxOutcomeLength = 200;
    public const string CustomerSource = "Showroom";

    /// <summary>The outcome of a visit nobody ended, closed when the customer came back on a later store day. Nobody chose it, and it says so.</summary>
    public const string EndedByReturnOutcome = "Ended when the customer came back.";

    /// <summary>The same salesperson is called to a visit at most once in this time.</summary>
    public static readonly TimeSpan CallInterval = TimeSpan.FromMinutes(1);

    private const string ClientKeyIndex = "IX_ShowroomVisit_ClientKey";

    /// <summary>How many open visits <see cref="OpenVisitsAsync"/> answers: the newest, so today's customers are never the ones left out.</summary>
    public const int MaxOpenVisits = 200;

    /// <summary>The board's accepted dates: wide, but far enough from DateOnly's ends that the UTC day range never overflows in any zone.</summary>
    public static readonly DateOnly MinBoardDate = new(1900, 1, 1);

    /// <inheritdoc cref="MinBoardDate"/>
    public static readonly DateOnly MaxBoardDate = new(9998, 12, 31);

    /// <summary>
    /// Logs a walk-in. With no salesperson named, the first <c>Available</c> queue member takes the up (409 when there is none). A
    /// named salesperson must be an active user holding <c>lead.write</c> at the rooftop (400 otherwise); when they are a queue member
    /// they take the up the same way, otherwise the queue is not touched. The taker becomes <c>WithCustomer</c> and moves to the bottom.
    /// A new customer is matched first (an existing phone or email match is reused, R14). The visit joins the customer's open
    /// opportunity at the rooftop (moved forward to <c>Showed</c>, never backwards) or a new one at <c>Showed</c>
    /// (<see cref="OpportunityService.ApplyVisit"/>), and gets a <c>Visit</c> activity. Enqueues <c>crm.showroom.visit_started</c> (with the
    /// signed-in person as its actor), and <c>crm.upqueue.changed</c> when the queue changed. <see cref="VisitStarted.CustomerCreated"/> says
    /// whether the new customer was really new.
    /// <para>
    /// <b>Return visits.</b> A customer has at most one open visit at a rooftop. One that arrived on the rooftop's today (or whose day cannot
    /// be told, for want of a time zone) refuses the walk-in (<see cref="ShowroomOutcome.CustomerAlreadyHere"/>), and nothing is ended. Open
    /// visits from earlier days only are ended with <see cref="EndedByReturnOutcome"/> at the moment of the new arrival, before the salesperson
    /// is chosen, so one they held can take the new visit.
    /// </para>
    /// <para>
    /// <b>Retries.</b> A <see cref="StartVisit.ClientKey"/> already used here (and for the same customer, when one is named) answers the visit it
    /// logged, whatever has happened to it since, and writes nothing; used otherwise it is <see cref="ShowroomOutcome.Conflict"/>. A typed person
    /// is not compared: the client makes a new key when the person changes.
    /// </para>
    /// </summary>
    public async Task<ShowroomResult> StartVisitAsync(StartVisit input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Showroom visits need a tenant context.");
        // Before the transaction: a settings read that misses the cache must not happen under the queue lock.
        var zone = await clock.TryZoneForAsync(input.RooftopId, ct);
        for (var again = false; ; again = true)
        {
            try
            {
                return await LeadTransaction.RunAsync(db, token => StartInTransactionAsync(tenantId, input, zone, token), ct);
            }
            catch (ShowroomAbort abort)
            {
                return abort.Result;
            }
            catch (DbUpdateException e) when (!again && db.Database.CurrentTransaction is null && IsClientKeyTaken(e))
            {
                // Another store's walk-in took the key after this one looked it up (at one store the queue lock makes them take turns). All of
                // it is rolled back; the second run finds the key.
            }
        }
    }

    private static bool IsClientKeyTaken(DbUpdateException e) =>
        e.InnerException is SqlException { Number: 2601 or 2627 } sql && sql.Message.Contains(ClientKeyIndex, StringComparison.Ordinal);

    private async Task<ShowroomResult> StartInTransactionAsync(Guid tenantId, StartVisit input, TimeZoneInfo? zone, CancellationToken ct)
    {
        var rooftopId = input.RooftopId;
        // 1. The queue, before anything else.
        var queue = await UpQueueService.LockAsync(db, rooftopId, ct);

        // 2. A walk-in that was logged already, before any other check: the customer is here because of it.
        if (input.ClientKey is { } key && await FindByKeyAsync(tenantId, key, input, ct) is { } logged)
            return logged;

        // 3. The ids the caller names, before anything is written.
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.SalespersonId is { } named && !await LeadRouter.IsEligibleAsync(db, named, rooftopId, ct))
            errors["salespersonId"] = "The salesperson must be an active user holding lead.write at the rooftop.";
        if (input.CustomerId is { } existingId && !await db.Set<Customer>().AnyAsync(c => c.Id == existingId, ct))
            errors["customerId"] = "No such customer.";
        if (errors.Count > 0)
            throw new ShowroomAbort(new ShowroomResult(ShowroomOutcome.Invalid, errors));

        // 4. Customer: matched or created (contact points written now, sorted), then its row locked.
        Guid customerId;
        var customerCreated = false;
        if (input.CustomerId is { } given)
        {
            customerId = given;
        }
        else
        {
            var match = await customers.CreateFromMatchAsync(db, input.NewCustomer!, ct);
            (customerId, customerCreated) = (match.CustomerId, match.Created);
            await db.SaveChangesAsync(ct);
        }

        await db.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Customer WITH (UPDLOCK, ROWLOCK) WHERE Id = {customerId}", ct);

        // 5. Opportunity (locked); a named one must be an open one of this customer here.
        var (found, existing) = await opportunities.FindForVisitAsync(customerId, rooftopId, input.OpportunityId, ct);
        if (!found)
            throw new ShowroomAbort(ShowroomResult.Invalid("opportunityId", "Must be an open opportunity of this customer at the rooftop."));

        // 6. The customer's open visits here (a customer made just now has none): one from today refuses, older ones are ended.
        var now = time.GetUtcNow().UtcDateTime;
        List<ShowroomVisit> open = customerCreated ? [] : await LockOpenVisitsAsync(tenantId, rooftopId, customerId, ct);
        if (open.Exists(v => !IsFromEarlierDay(zone, v.ArrivedAt, now)))
            throw new ShowroomAbort(new ShowroomResult(
                ShowroomOutcome.CustomerAlreadyHere, OpenVisit: new OpenVisitRef(open[0].Id, open[0].ArrivedAt, open[0].SalespersonId)));
        var queueChanged = false;
        foreach (var earlier in open)
        {
            queueChanged |= await EndInTransactionAsync(earlier, queue, EndedByReturnOutcome, now, ct);
            // Saved one by one: whether a salesperson still has an open visit is asked of the database.
            await db.SaveChangesAsync(ct);
        }

        // 7. The salesperson, after the earlier visits ended: one of theirs may have been the only thing in the way.
        UpQueue? taker;
        Guid salespersonId;
        if (input.SalespersonId is { } chosen)
        {
            taker = queue.FirstOrDefault(q => q.UserId == chosen);
            salespersonId = chosen;
        }
        else
        {
            taker = await NextUpAsync(queue, rooftopId, except: null, ct);
            salespersonId = taker.UserId;
        }

        // 8. The new visit.
        if (taker is not null)
        {
            taker.Status = UpQueueStatus.WithCustomer;
            UpQueueService.MoveToBottom(queue, taker);
            queueChanged = true;
        }

        var opportunity = opportunities.ApplyVisit(existing, tenantId, customerId, rooftopId, salespersonId);
        var visit = new ShowroomVisit
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, OpportunityId = opportunity.Id,
            ArrivedAt = now, SalespersonId = salespersonId, UpType = input.UpType,
            ClientKey = input.ClientKey,
        };
        db.Add(visit);
        db.Add(new Activity
        {
            TenantId = tenantId, CustomerId = customerId, LeadId = opportunity.LeadId, OpportunityId = opportunity.Id, Kind = ActivityKind.Visit,
            Direction = Direction.Inbound, Body = $"Showroom visit ({input.UpType}).", UserId = salespersonId, OccurredAt = now,
        });

        db.Outbox.Enqueue(ShowroomEvents.VisitStarted,
            new ShowroomVisitStartedEvent(visit.Id, rooftopId, salespersonId, ActorUserId: db.Tenant.UserId), rooftopId);
        if (queueChanged)
            UpQueueService.EnqueueChanged(db, rooftopId);
        return new ShowroomResult(ShowroomOutcome.Ok, Visit: new VisitStarted(
            visit.Id, customerId, opportunity.Id, salespersonId, customerCreated, Replayed: false, open.Count > 0 ? open[0].Id : null));
    }

    /// <summary>
    /// The answer to a walk-in whose key a visit of the dealership already has, or null when none has it. Reads past the soft-delete filter, as
    /// the unique index does: a deleted visit's key is used too, and is a conflict.
    /// </summary>
    private async Task<ShowroomResult?> FindByKeyAsync(Guid tenantId, Guid key, StartVisit input, CancellationToken ct)
    {
        var visit = await db.Set<ShowroomVisit>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(v => v.TenantId == tenantId && v.ClientKey == key, ct);
        if (visit is null)
            return null;
        // A visit logged with a key has an opportunity and a salesperson.
        if (visit.IsDeleted || visit.RooftopId != input.RooftopId || (input.CustomerId is { } named && named != visit.CustomerId)
            || visit.OpportunityId is not { } opportunityId || visit.SalespersonId is not { } salespersonId)
            return ShowroomResult.Of(ShowroomOutcome.Conflict);

        // What the first answer said beside the visit itself is not stored, but the rows tell. A customer whose source is the showroom was made
        // by a walk-in, their first one. (A lead source with that very name is the exception: a replay then says created; it only words a notice.)
        var customerVisits = db.Set<ShowroomVisit>().AsNoTracking().Where(v => v.TenantId == tenantId && v.CustomerId == visit.CustomerId && v.Id != visit.Id);
        var created = await db.Set<Customer>().AnyAsync(c => c.Id == visit.CustomerId && c.Source == CustomerSource, ct)
            && !await customerVisits.AnyAsync(v => v.ArrivedAt <= visit.ArrivedAt, ct);
        var ended = await customerVisits
            .Where(v => v.RooftopId == visit.RooftopId && v.DepartedAt == visit.ArrivedAt && v.Outcome == EndedByReturnOutcome)
            .OrderByDescending(v => v.ArrivedAt).ThenByDescending(v => v.Id).Select(v => (Guid?)v.Id).FirstOrDefaultAsync(ct);
        return new ShowroomResult(ShowroomOutcome.Ok, Visit: new VisitStarted(
            visit.Id, visit.CustomerId, opportunityId, salespersonId, created, Replayed: true, ended));
    }

    /// <summary>The customer's visits at the rooftop with no <c>DepartedAt</c>, newest first, tracked and locked.</summary>
    private Task<List<ShowroomVisit>> LockOpenVisitsAsync(Guid tenantId, Guid rooftopId, Guid customerId, CancellationToken ct) =>
        db.Set<ShowroomVisit>()
            .FromSql($"""
                SELECT * FROM crm.ShowroomVisit WITH (UPDLOCK, ROWLOCK)
                WHERE TenantId = {tenantId} AND RooftopId = {rooftopId} AND CustomerId = {customerId} AND DepartedAt IS NULL AND IsDeleted = 0
                """)
            .OrderByDescending(v => v.ArrivedAt).ThenByDescending(v => v.Id).ToListAsync(ct);

    /// <summary>Whether <paramref name="arrivedAt"/> lies on a local day before today's in <paramref name="zone"/>; false without a zone (the safe side).</summary>
    private static bool IsFromEarlierDay(TimeZoneInfo? zone, DateTime arrivedAt, DateTime now) =>
        zone is not null && RooftopClock.ToLocal(zone, arrivedAt).Date < RooftopClock.ToLocal(zone, now).Date;

    /// <summary>
    /// In position order, the first <c>Available</c> member still eligible (active, <c>lead.write</c> at the rooftop, checked against the tables)
    /// other than <paramref name="except"/>. Ineligible members are skipped and their rows left as they are; a manager removes them
    /// (<see cref="UpQueueService.RemoveAsync"/>). Nobody: the unit is refused (<see cref="ShowroomOutcome.NoSalespersonAvailable"/>).
    /// </summary>
    private async Task<UpQueue> NextUpAsync(List<UpQueue> queue, Guid rooftopId, Guid? except, CancellationToken ct)
    {
        foreach (var candidate in queue.Where(q => q.Status == UpQueueStatus.Available && q.UserId != except))
        {
            if (await LeadRouter.IsEligibleAsync(db, candidate.UserId, rooftopId, ct))
                return candidate;
        }

        throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.NoSalespersonAvailable));
    }

    /// <summary>
    /// Puts <paramref name="salespersonId"/>'s queue status right when <paramref name="exceptVisitId"/> stops being theirs: back to
    /// <c>Available</c>, where they stand, only while they are a member in <c>WithCustomer</c> with no other open visit at the rooftop. True when
    /// it changed.
    /// </summary>
    private async Task<bool> FreeIfIdleAsync(List<UpQueue> queue, Guid rooftopId, Guid salespersonId, Guid exceptVisitId, CancellationToken ct)
    {
        if (queue.FirstOrDefault(q => q.UserId == salespersonId && q.Status == UpQueueStatus.WithCustomer) is not { } member
            || await UpQueueService.HasOpenVisitAsync(db, rooftopId, salespersonId, exceptVisitId, ct))
            return false;
        member.Status = UpQueueStatus.Available;
        return true;
    }

    /// <summary>
    /// Ends <paramref name="visit"/> (tracked, locked, still open) inside the caller's transaction, which holds the rooftop's
    /// <paramref name="queue"/> lock: sets <c>DepartedAt</c> and the outcome, puts the salesperson's queue status right as
    /// <see cref="DepartAsync"/> says, and enqueues <c>crm.showroom.visit_ended</c>. True when the queue changed: the caller then enqueues
    /// <c>crm.upqueue.changed</c>, once for its whole transaction. The caller saves, before it ends another visit.
    /// </summary>
    internal async Task<bool> EndInTransactionAsync(ShowroomVisit visit, List<UpQueue> queue, string outcome, DateTime now, CancellationToken ct)
    {
        visit.DepartedAt = now < visit.ArrivedAt ? visit.ArrivedAt : now;
        visit.Outcome = outcome;
        var queueChanged = visit.SalespersonId is { } salesperson && await FreeIfIdleAsync(queue, visit.RooftopId, salesperson, visit.Id, ct);
        db.Outbox.Enqueue(ShowroomEvents.VisitEnded, new ShowroomVisitEndedEvent(visit.Id, visit.RooftopId, visit.SalespersonId), visit.RooftopId);
        return queueChanged;
    }

    /// <summary>
    /// Ends a visit: sets <c>DepartedAt</c> (now) and the outcome, and enqueues <c>crm.showroom.visit_ended</c>. The salesperson goes
    /// back to <c>Available</c>, keeping the position taken at pickup, only while they are still a queue member in <c>WithCustomer</c>
    /// with no other open visit at the rooftop (then <c>crm.upqueue.changed</c>); someone who left the queue or is <c>Away</c> is left
    /// alone. A visit that already ended is <see cref="ShowroomOutcome.VisitAlreadyEnded"/>; one outside <paramref name="allowedRooftops"/>
    /// is <see cref="ShowroomOutcome.NotFound"/>.
    /// </summary>
    public async Task<ShowroomResult> DepartAsync(Guid visitId, string outcome, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var rooftop = await db.Set<ShowroomVisit>().AsNoTracking().Where(v => v.Id == visitId).Select(v => (Guid?)v.RooftopId).SingleOrDefaultAsync(ct);
        if (rooftop is not { } rooftopId || !allowedRooftops.Contains(rooftopId))
            return ShowroomResult.Of(ShowroomOutcome.NotFound);

        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                var queue = await UpQueueService.LockAsync(db, rooftopId, token);
                var visit = await LockVisitAsync(visitId, token);
                if (visit.DepartedAt is not null)
                    throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.VisitAlreadyEnded));

                if (await EndInTransactionAsync(visit, queue, outcome, time.GetUtcNow().UtcDateTime, token))
                    UpQueueService.EnqueueChanged(db, rooftopId);
                return ShowroomResult.Ok;
            }, ct);
        }
        catch (ShowroomAbort abort)
        {
            return abort.Result;
        }
    }

    private Task<ShowroomVisit> LockVisitAsync(Guid visitId, CancellationToken ct) =>
        db.Set<ShowroomVisit>().FromSql($"SELECT * FROM crm.ShowroomVisit WITH (UPDLOCK, ROWLOCK) WHERE Id = {visitId}").SingleAsync(ct);

    /// <summary>
    /// Asks the visit's salesperson to come back to the customer (CRM return visits Task 2, design 4.4): a note on the customer's timeline
    /// (<see cref="VisitNotes"/>) and <c>crm.showroom.visit_called</c>, which the realtime layer sends to them. The visit does not change.
    /// <see cref="ShowroomResult.Called"/> is false, and nothing is written, when its present salesperson was
    /// called less than <see cref="CallInterval"/> ago, when it has none, or when it is the caller's own. True says that they were sent a call, not that they saw it.
    /// An ended visit is <see cref="ShowroomOutcome.VisitAlreadyEnded"/>; one outside <paramref name="allowedRooftops"/> is
    /// <see cref="ShowroomOutcome.NotFound"/>.
    /// </summary>
    public Task<ShowroomResult> CallSalespersonAsync(Guid visitId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ChangeVisitAsync(visitId, allowedRooftops, async (at, actor, _, token) =>
        {
            var visit = await LockVisitAsync(visitId, token);
            if (visit.DepartedAt is not null)
                throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.VisitAlreadyEnded));
            if (visit.SalespersonId is not { } salesperson || salesperson == actor)
                return ShowroomResult.Ok;

            // An activity has no visit id: this visit's calls are those about its opportunity since it began. Only those to the person who has
            // it now count: after a handover the new one has not been told.
            var now = time.GetUtcNow().UtcDateTime;
            var since = now - CallInterval;
            var toThem = VisitNotes.CalledEnding(salesperson);
            if (await db.Set<Activity>().AnyAsync(a => a.CustomerId == visit.CustomerId && a.OpportunityId == visit.OpportunityId && a.UserId == null
                    && a.Outcome == VisitNotes.CalledOutcome && a.OccurredAt > since && a.OccurredAt >= visit.ArrivedAt
                    && a.Body!.EndsWith(toThem), token))
                return ShowroomResult.Ok;

            AddNote(visit, VisitNotes.CalledOutcome, VisitNotes.Called(actor, salesperson), now);
            db.Outbox.Enqueue(ShowroomEvents.VisitCalled, new ShowroomVisitCalledEvent(visitId, at.RooftopId, salesperson, actor), at.RooftopId);
            return new ShowroomResult(ShowroomOutcome.Ok, Called: true);
        }, ct);

    /// <summary>
    /// Gives an open visit to another salesperson (CRM return visits Task 2, design 4.5). <see cref="HandOverTo.Next"/>: the next person up, chosen
    /// as a walk-in chooses but never the visit's own salesperson; they take the turn (<c>WithCustomer</c>, to the bottom); nobody is
    /// <see cref="ShowroomOutcome.NoSalespersonAvailable"/>. <see cref="HandOverTo.Me"/>: the caller, who must be able to take customers at the
    /// rooftop (<see cref="LeadRouter.IsEligibleAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/>, else
    /// <see cref="ShowroomOutcome.Invalid"/>); a member becomes <c>WithCustomer</c> where they stand, so nobody's turn is taken.
    /// <para>
    /// The earlier salesperson is put right as when a visit ends. The visit's opportunity follows by the rule of a lead's assignment: when nobody
    /// or the earlier salesperson owns it, and never once it is Sold or Lost. A note is left (<see cref="VisitNotes"/>) and
    /// <c>crm.showroom.visit_handed_over</c> enqueued, then <c>crm.upqueue.changed</c> when the queue changed.
    /// </para>
    /// <para>
    /// A visit that has ended, or whose salesperson is not <paramref name="expectedSalespersonId"/> (null: none), is
    /// <see cref="ShowroomOutcome.VisitChanged"/>. One that is the caller's already, as they saw, stays as it is and nothing is written.
    /// Whether the salesperson was called first is not judged here: that is a rule of the page.
    /// </para>
    /// </summary>
    public Task<ShowroomResult> HandOverAsync(
        Guid visitId, HandOverTo to, Guid? expectedSalespersonId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ChangeVisitAsync(visitId, allowedRooftops, async (at, actor, queue, token) =>
        {
            var opportunity = at.OpportunityId is { } opportunityId
                ? await db.Set<Opportunity>().FromSql($"SELECT * FROM crm.Opportunity WITH (UPDLOCK, ROWLOCK) WHERE Id = {opportunityId}")
                    .SingleOrDefaultAsync(token)
                : null;
            var visit = await LockVisitAsync(visitId, token);
            var from = visit.SalespersonId;
            if (visit.DepartedAt is not null || from != expectedSalespersonId)
                throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.VisitChanged));

            Guid taker;
            var queueChanged = false;
            if (to == HandOverTo.Next)
            {
                var next = await NextUpAsync(queue, at.RooftopId, except: from, token);
                next.Status = UpQueueStatus.WithCustomer;
                UpQueueService.MoveToBottom(queue, next);
                taker = next.UserId;
                queueChanged = true;
            }
            else
            {
                if (from == actor)
                    return new ShowroomResult(ShowroomOutcome.Ok, SalespersonId: actor);
                if (!await LeadRouter.IsEligibleAsync(db, actor, at.RooftopId, token))
                    throw new ShowroomAbort(ShowroomResult.Invalid("to", "You cannot take customers at this store."));
                taker = actor;
                if (queue.FirstOrDefault(q => q.UserId == actor && q.Status != UpQueueStatus.WithCustomer) is { } member)
                {
                    member.Status = UpQueueStatus.WithCustomer;
                    queueChanged = true;
                }
            }

            if (from is { } earlier)
                queueChanged |= await FreeIfIdleAsync(queue, at.RooftopId, earlier, visitId, token);
            visit.SalespersonId = taker;
            if (opportunity is not null && OpportunityService.IsOpen(opportunity.Stage)
                && (opportunity.SalespersonId is null || opportunity.SalespersonId == from))
                opportunity.SalespersonId = taker;

            AddNote(visit, VisitNotes.HandedOverOutcome, VisitNotes.HandedOver(from, taker), time.GetUtcNow().UtcDateTime);
            db.Outbox.Enqueue(ShowroomEvents.VisitHandedOver, new ShowroomVisitHandedOverEvent(visitId, at.RooftopId, from, taker, actor), at.RooftopId);
            if (queueChanged)
                UpQueueService.EnqueueChanged(db, at.RooftopId);
            return new ShowroomResult(ShowroomOutcome.Ok, SalespersonId: taker);
        }, ct);

    /// <summary>What never changes about a visit, read before any lock.</summary>
    private sealed record VisitPlace(Guid RooftopId, Guid CustomerId, Guid? OpportunityId);

    /// <summary>
    /// Runs <paramref name="change"/> on a visit in <paramref name="allowedRooftops"/> with the signed-in person as its actor, holding the queue
    /// lock and then the customer's row; the change locks the opportunity, when it needs it, and then the visit.
    /// </summary>
    private async Task<ShowroomResult> ChangeVisitAsync(
        Guid visitId, IReadOnlySet<Guid> allowedRooftops, Func<VisitPlace, Guid, List<UpQueue>, CancellationToken, Task<ShowroomResult>> change,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var place = await db.Set<ShowroomVisit>().AsNoTracking().Where(v => v.Id == visitId)
            .Select(v => new VisitPlace(v.RooftopId, v.CustomerId, v.OpportunityId)).SingleOrDefaultAsync(ct);
        if (place is null || !allowedRooftops.Contains(place.RooftopId) || db.Tenant.UserId is not { } actor)
            return ShowroomResult.Of(ShowroomOutcome.NotFound);

        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                var queue = await UpQueueService.LockAsync(db, place.RooftopId, token);
                await db.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Customer WITH (UPDLOCK, ROWLOCK) WHERE Id = {place.CustomerId}", token);
                return await change(place, actor, queue, token);
            }, ct);
        }
        catch (ShowroomAbort abort)
        {
            return abort.Result;
        }
    }

    /// <summary>A system note about the visit on the customer's timeline (no user: see <see cref="VisitNotes"/>).</summary>
    private void AddNote(ShowroomVisit visit, string outcome, string body, DateTime now) => db.Add(new Activity
    {
        TenantId = visit.TenantId, CustomerId = visit.CustomerId, OpportunityId = visit.OpportunityId, Kind = ActivityKind.Note, Direction = null,
        Outcome = outcome, Body = body, OccurredAt = now,
    });

    /// <summary>
    /// Every visit at the rooftop with no <c>DepartedAt</c>, whatever day it arrived (one left open overnight is on no "today" board), oldest
    /// first; past <see cref="MaxOpenVisits"/> the oldest are left out and <see cref="OpenVisits.More"/> is true. Needs no time zone. Names as
    /// <see cref="BoardAsync"/> reads them.
    /// </summary>
    public async Task<OpenVisits> OpenVisitsAsync(Guid rooftopId, CancellationToken ct)
    {
        var visits = await OpenVisitsQuery(db, rooftopId).ToListAsync(ct);
        var more = visits.Count > MaxOpenVisits;
        if (more)
            visits.RemoveAt(visits.Count - 1);
        visits.Reverse();
        return new OpenVisits(await RowsAsync(visits, ct), more);
    }

    /// <summary>The newest open visits, newest first, one past the cap (that one only says there are more, so nothing is counted).</summary>
    internal static IQueryable<ShowroomVisit> OpenVisitsQuery(PlatformDbContext db, Guid rooftopId) =>
        OpenVisitsAt(db, rooftopId).AsNoTracking()
            .OrderByDescending(v => v.ArrivedAt).ThenByDescending(v => v.Id).Take(MaxOpenVisits + 1);

    /// <summary>
    /// The rooftop's visits with no <c>DepartedAt</c>, to compose on: always a seek on <c>IX_ShowroomVisit_Open</c>, by dealership and rooftop.
    /// <c>FORCESEEK</c>, as in <see cref="UpQueueService.LockAsync"/>, because left to itself SQL Server judges a read of all of a dealership's
    /// visits by the average dealership: with many small ones, one with a long history has all of it read (seen on SQL Server 2022).
    /// <para>
    /// Two things follow. The index is required: without it the query fails, so it is not to be dropped or renamed (the note on its migration,
    /// that answers are the same without it, was written before this). And the index's filter must stay written out here
    /// (<c>DepartedAt IS NULL AND IsDeleted = 0</c>, no parameters), or SQL Server refuses the query. The soft-delete filter and row-level
    /// security apply as to every read.
    /// </para>
    /// </summary>
    internal static IQueryable<ShowroomVisit> OpenVisitsAt(PlatformDbContext db, Guid rooftopId)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Showroom visits need a tenant context.");
        return db.Set<ShowroomVisit>().FromSql($"""
            SELECT * FROM crm.ShowroomVisit WITH (FORCESEEK (IX_ShowroomVisit_Open (TenantId, RooftopId)))
            WHERE TenantId = {tenantId} AND RooftopId = {rooftopId} AND DepartedAt IS NULL AND IsDeleted = 0
            """);
    }

    /// <summary>
    /// The rooftop's visits that arrived on the rooftop-local <paramref name="date"/> (default: today there), newest first.
    /// <paramref name="date"/> must lie in <see cref="MinBoardDate"/>..<see cref="MaxBoardDate"/> (the endpoint answers 400 otherwise).
    /// Null when the rooftop has no known time zone, so no day either (<see cref="RooftopClock.TryZoneForAsync"/>; the endpoint answers 409).
    /// </summary>
    public async Task<IReadOnlyList<BoardVisit>?> BoardAsync(Guid rooftopId, DateOnly? date, CancellationToken ct)
    {
        if (date is { } d && (d < MinBoardDate || d > MaxBoardDate))
            throw new ArgumentOutOfRangeException(nameof(date), d, "Outside the board's date range.");
        if (await clock.TryZoneForAsync(rooftopId, ct) is not { } zone)
            return null;
        var day = date ?? DateOnly.FromDateTime(RooftopClock.ToLocal(zone, time.GetUtcNow().UtcDateTime));
        var (from, to) = RooftopClock.DayRange(zone, day, day);

        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Showroom visits need a tenant context.");
        var visits = await db.Set<ShowroomVisit>().AsNoTracking()
            .Where(v => v.TenantId == tenantId && v.RooftopId == rooftopId && v.ArrivedAt >= from && v.ArrivedAt < to)
            .OrderByDescending(v => v.ArrivedAt).ThenByDescending(v => v.Id).ToListAsync(ct);
        return await RowsAsync(visits, ct);
    }

    /// <summary><paramref name="visits"/> in their order with the customers' and salespeople's names: one read of each, none without visits.</summary>
    private async Task<IReadOnlyList<BoardVisit>> RowsAsync(List<ShowroomVisit> visits, CancellationToken ct)
    {
        if (visits.Count == 0)
            return [];
        var customerIds = visits.Select(v => v.CustomerId).Distinct().ToList();
        var userIds = visits.Where(v => v.SalespersonId is not null).Select(v => v.SalespersonId!.Value).Distinct().ToList();
        var names = await db.Set<Customer>().AsNoTracking().Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.CompanyName }).ToDictionaryAsync(c => c.Id, ct);
        // Salespeople's names through the people directory, one read for all the rows (none when no visit has a salesperson); an unreachable
        // key-encryption key (past the key cache) answers 503 through the global handler; accepted.
        var people = userIds.Count == 0 ? new Dictionary<Guid, string>() : await directory.NamesOfAsync(db, userIds, ct);

        return [.. visits.Select(v =>
        {
            string? customerName = null;
            if (names.TryGetValue(v.CustomerId, out var c))
            {
                var person = string.Join(' ', new[] { c.FirstName, c.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                customerName = person.Length > 0 ? person : c.CompanyName;
            }

            var salespersonName = v.SalespersonId is { } s && people.TryGetValue(s, out var n) ? n : null;
            return new BoardVisit(v.Id, v.CustomerId, customerName, v.OpportunityId, v.SalespersonId, salespersonName, v.UpType.ToString(),
                v.ArrivedAt, v.DepartedAt, v.Outcome);
        })];
    }
}
