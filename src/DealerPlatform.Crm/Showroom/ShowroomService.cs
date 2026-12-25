using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Showroom;

/// <summary>A walk-in to log. Exactly one of <see cref="CustomerId"/> and <see cref="NewCustomer"/> (the endpoint has checked the shapes).</summary>
public sealed record StartVisit(
    Guid RooftopId, Guid? CustomerId, NewCustomer? NewCustomer, UpType UpType, Guid? SalespersonId, Guid? OpportunityId);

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
    /// </summary>
    public async Task<ShowroomResult> StartVisitAsync(StartVisit input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Showroom visits need a tenant context.");
        try
        {
            return await LeadTransaction.RunAsync(db, token => StartInTransactionAsync(tenantId, input, token), ct);
        }
        catch (ShowroomAbort abort)
        {
            return abort.Result;
        }
    }

    private async Task<ShowroomResult> StartInTransactionAsync(Guid tenantId, StartVisit input, CancellationToken ct)
    {
        var rooftopId = input.RooftopId;
        // 1. The queue, before anything else.
        var queue = await UpQueueService.LockAsync(db, rooftopId, ct);

        // 2. Everything that can refuse the walk-in, before anything is written.
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.SalespersonId is { } named && !await LeadRouter.IsEligibleAsync(db, named, rooftopId, ct))
            errors["salespersonId"] = "The salesperson must be an active user holding lead.write at the rooftop.";
        if (input.CustomerId is { } existingId && !await db.Set<Customer>().AnyAsync(c => c.Id == existingId, ct))
            errors["customerId"] = "No such customer.";
        if (errors.Count > 0)
            throw new ShowroomAbort(new ShowroomResult(ShowroomOutcome.Invalid, errors));

        UpQueue? taker;
        Guid salespersonId;
        if (input.SalespersonId is { } chosen)
        {
            taker = queue.FirstOrDefault(q => q.UserId == chosen);
            salespersonId = chosen;
        }
        else
        {
            // In position order, the first Available member still eligible (active, lead.write at the rooftop, checked against the
            // tables). Ineligible members are skipped and their rows left as they are; a manager removes them (UpQueueService.RemoveAsync).
            taker = null;
            foreach (var candidate in queue.Where(q => q.Status == UpQueueStatus.Available))
            {
                if (await LeadRouter.IsEligibleAsync(db, candidate.UserId, rooftopId, ct))
                {
                    taker = candidate;
                    break;
                }
            }

            if (taker is null)
                throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.NoSalespersonAvailable));
            salespersonId = taker.UserId;
        }

        // 3. Customer: matched or created (contact points written now, sorted), then its row locked.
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

        // 4. Opportunity (locked); a named one must be an open one of this customer here.
        var (found, existing) = await opportunities.FindForVisitAsync(customerId, rooftopId, input.OpportunityId, ct);
        if (!found)
            throw new ShowroomAbort(ShowroomResult.Invalid("opportunityId", "Must be an open opportunity of this customer at the rooftop."));

        // 5. Writes.
        var queueChanged = false;
        if (taker is not null)
        {
            taker.Status = UpQueueStatus.WithCustomer;
            UpQueueService.MoveToBottom(queue, taker);
            queueChanged = true;
        }

        var opportunity = opportunities.ApplyVisit(existing, tenantId, customerId, rooftopId, salespersonId);
        var now = time.GetUtcNow().UtcDateTime;
        var visit = new ShowroomVisit
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, OpportunityId = opportunity.Id,
            ArrivedAt = now, SalespersonId = salespersonId, UpType = input.UpType,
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
        return new ShowroomResult(ShowroomOutcome.Ok, Visit: new VisitStarted(visit.Id, customerId, opportunity.Id, salespersonId, customerCreated));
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
                var visit = await db.Set<ShowroomVisit>()
                    .FromSql($"SELECT * FROM crm.ShowroomVisit WITH (UPDLOCK, ROWLOCK) WHERE Id = {visitId}").SingleAsync(token);
                if (visit.DepartedAt is not null)
                    throw new ShowroomAbort(ShowroomResult.Of(ShowroomOutcome.VisitAlreadyEnded));

                var now = time.GetUtcNow().UtcDateTime;
                visit.DepartedAt = now < visit.ArrivedAt ? visit.ArrivedAt : now;
                visit.Outcome = outcome;
                if (visit.SalespersonId is { } salesperson
                    && queue.FirstOrDefault(q => q.UserId == salesperson && q.Status == UpQueueStatus.WithCustomer) is { } member
                    && !await UpQueueService.HasOpenVisitAsync(db, rooftopId, salesperson, visit.Id, token))
                {
                    member.Status = UpQueueStatus.Available;
                    UpQueueService.EnqueueChanged(db, rooftopId);
                }

                db.Outbox.Enqueue(ShowroomEvents.VisitEnded, new ShowroomVisitEndedEvent(visit.Id, rooftopId, visit.SalespersonId), rooftopId);
                return ShowroomResult.Ok;
            }, ct);
        }
        catch (ShowroomAbort abort)
        {
            return abort.Result;
        }
    }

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

    /// <summary>
    /// The newest open visits, newest first, one past the cap (that one only says there are more, so nothing is counted). Two things keep it a
    /// seek on <c>IX_ShowroomVisit_Open</c> instead of a read of all the visits there ever were: the predicate implies that index's filter
    /// (<c>DepartedAt IS NULL</c> here, <c>IsDeleted = 0</c> from the soft-delete filter), and the dealership is named (row-level security
    /// checks it anyway, but in the plans checked for this query, SQL Server 2022 with a few thousand rows, it read all of the
    /// dealership's visits without this term).
    /// </summary>
    internal static IQueryable<ShowroomVisit> OpenVisitsQuery(PlatformDbContext db, Guid rooftopId)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Showroom visits need a tenant context.");
        return db.Set<ShowroomVisit>().AsNoTracking()
            .Where(v => v.TenantId == tenantId && v.RooftopId == rooftopId && v.DepartedAt == null)
            .OrderByDescending(v => v.ArrivedAt).ThenByDescending(v => v.Id).Take(MaxOpenVisits + 1);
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
