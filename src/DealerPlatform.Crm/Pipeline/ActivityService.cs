using System.Globalization;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Showroom;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Pipeline;

/// <summary>What a caller asks to log (already parsed: enums are real, the time is UTC or null for "now").</summary>
public sealed record ActivityInput(
    ActivityKind Kind, Direction? Direction, string? Outcome, int? DurationSeconds, string? Body, Guid? CustomerId, Guid? LeadId,
    Guid? OpportunityId, DateTime? OccurredAt);

/// <summary>
/// One row of a customer's timeline: an <see cref="Activity"/> or a <see cref="Message"/> (<paramref name="Type"/>).
/// <paramref name="UserId"/> and <paramref name="UserDisplayName"/> name who logged an activity, or who wrote a message to the customer: only
/// a person's own message (outbound, <see cref="MessagePurpose.Conversational"/>) names them; automated, reminder, campaign and transactional
/// messages and the customer's replies name nobody, even when a person was signed in when they were queued.
/// </summary>
public sealed record TimelineItem(
    string Type, Guid Id, DateTime At, string? Kind, string? Direction, string? Outcome, int? DurationSeconds, string? Body, Guid? UserId,
    Guid? LeadId, Guid? OpportunityId, Guid? ConversationId, string? Channel, string? Subject, string? DeliveryStatus, string? UserDisplayName);

/// <param name="Items">Newest first.</param>
/// <param name="NextBefore">The cursor for the next (older) page, null on the last page.</param>
public sealed record TimelinePage(IReadOnlyList<TimelineItem> Items, string? NextBefore);

/// <summary>
/// A position in the merged timeline: rows strictly older than <paramref name="At"/>, plus, when <paramref name="Id"/> is set, the
/// rows at exactly <paramref name="At"/> that sort after <paramref name="Id"/> (see <see cref="ActivityService.TimelineAsync"/>).
/// </summary>
public readonly record struct TimelineCursor(DateTime At, Guid? Id)
{
    /// <summary>Parses <c>{ISO-8601 instant}</c> or <c>{ISO-8601 instant}_{guid}</c>; false when it is neither.</summary>
    public static bool TryParse(string? text, out TimelineCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var parts = text.Trim().Split('_');
        if (parts.Length > 2 || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            return false;
        Guid? id = null;
        if (parts.Length == 2)
        {
            if (!Guid.TryParse(parts[1], out var parsed))
                return false;
            id = parsed;
        }

        cursor = new TimelineCursor(DateTime.SpecifyKind(at.UtcDateTime, DateTimeKind.Utc), id);
        return true;
    }

    public override string ToString() => At.ToString("O", CultureInfo.InvariantCulture) + (Id is { } id ? "_" + id : "");
}

/// <summary>
/// Activity log and customer timeline (Plan 3 Task 10). Scoped: works on the request's <see cref="PlatformDbContext"/>. Callers have
/// checked the route permission; row scope comes in as rooftop sets. Writes only <c>crm.*</c>, and the lead's first-response job via
/// <see cref="LeadService"/>. Activity and message bodies are customer data: nothing here logs them.
/// <para>
/// <b>Scope of activities.</b> <c>crm.Activity</c> has no rooftop of its own. An activity linked to a lead or opportunity belongs to
/// that row's rooftop and is hidden (404 when logging, omitted from the timeline) when the rooftop is not in the caller's scope; one
/// linked to both must pass for both. A customer-only activity is visible tenant-wide to anyone with <c>customer.read</c> (customers
/// are tenant-wide; Task 3 ruling). A <see cref="Message"/> belongs to its conversation's rooftop (null: tenant-wide).
/// </para>
/// </summary>
public sealed class ActivityService(PlatformDbContext db, LeadService leads, TimeProvider time, ICrmPeopleNames people)
{
    public const int MaxBodyLength = 10_000;
    public const int MaxOutcomeLength = 200;
    public const int MaxDurationSeconds = 86_400;

    /// <summary>How far ahead of the server clock an <c>OccurredAt</c> may be (clock skew between a phone and the server).</summary>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    public const int MaxTake = 100;

    /// <summary>
    /// Logs an activity. <paramref name="leadWriteRooftops"/> is where the caller holds <c>lead.write</c>; a lead or opportunity
    /// elsewhere (or missing) is <see cref="PipelineOutcome.NotFound"/>. A customer-only activity needs the customer to exist
    /// (RLS: this tenant's). <c>CustomerId</c> is filled from the lead or opportunity so the entry shows on the customer's
    /// timeline; a given customer that does not match is invalid. An outbound Call, Email or Sms on a lead records the lead's first
    /// response at <c>OccurredAt</c> in the same transaction (<see cref="LeadService.RecordFirstResponseAsync"/>): that bumps the lead's
    /// RowVersion, so a client holding the lead's ETag gets 412 on its next change and must re-read.
    /// </summary>
    public async Task<PipelineResult> CreateAsync(ActivityInput input, IReadOnlySet<Guid> leadWriteRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = time.GetUtcNow().UtcDateTime;
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.CustomerId is null && input.LeadId is null && input.OpportunityId is null)
            errors["customerId"] = "Link the activity to a customer, lead or opportunity.";
        if (!Enum.IsDefined(input.Kind) || input.Kind == ActivityKind.TaskCompleted)
            errors["kind"] = "Must be Call, Email, Sms, Note or Visit.";
        if (input.Direction is { } d && !Enum.IsDefined(d))
            errors["direction"] = "Must be Inbound or Outbound.";
        if (input.Outcome?.Length > MaxOutcomeLength)
            errors["outcome"] = $"At most {MaxOutcomeLength} characters.";
        if (input.Body?.Length > MaxBodyLength)
            errors["body"] = $"At most {MaxBodyLength} characters.";
        if (input.DurationSeconds is < 0 or > MaxDurationSeconds)
            errors["durationSeconds"] = $"Must be between 0 and {MaxDurationSeconds}.";
        var occurredAt = input.OccurredAt ?? now;
        if (occurredAt > now + MaxFutureSkew)
            errors["occurredAt"] = "Must not be more than 5 minutes in the future.";
        if (errors.Count > 0)
            return new PipelineResult(PipelineOutcome.Invalid, errors);

        return await LeadTransaction.RunAsync(db, async token =>
            {
                Guid? customerId = input.CustomerId;
                if (input.LeadId is { } leadId)
                {
                    var lead = await db.Set<Lead>().AsNoTracking().SingleOrDefaultAsync(l => l.Id == leadId && !l.IsDeleted, token);
                    if (lead is null || !leadWriteRooftops.Contains(lead.RooftopId))
                        return PipelineResult.Of(PipelineOutcome.NotFound);
                    if (customerId is not null && customerId != lead.CustomerId)
                        return PipelineResult.Invalid("customerId", "The lead belongs to a different customer.");
                    customerId = lead.CustomerId;
                }

                if (input.OpportunityId is { } opportunityId)
                {
                    var opportunity = await db.Set<Opportunity>().AsNoTracking().SingleOrDefaultAsync(o => o.Id == opportunityId && !o.IsDeleted, token);
                    if (opportunity is null || !leadWriteRooftops.Contains(opportunity.RooftopId))
                        return PipelineResult.Of(PipelineOutcome.NotFound);
                    if (customerId is not null && customerId != opportunity.CustomerId)
                        return PipelineResult.Invalid("opportunityId", "The opportunity belongs to a different customer.");
                    if (input.LeadId is { } linkedLead && opportunity.LeadId != linkedLead)
                        return PipelineResult.Invalid("opportunityId", "The opportunity belongs to a different lead.");
                    customerId = opportunity.CustomerId;
                }
                else if (input.LeadId is null && !await db.Set<Customer>().AnyAsync(c => c.Id == customerId!.Value && !c.IsDeleted, token))
                {
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                }

                var activity = new Activity
                {
                    TenantId = db.Tenant.TenantId ?? Guid.Empty, CustomerId = customerId, LeadId = input.LeadId, OpportunityId = input.OpportunityId,
                    Kind = input.Kind, Direction = input.Direction, Outcome = input.Outcome?.Trim(), DurationSeconds = input.DurationSeconds,
                    Body = input.Body, UserId = db.Tenant.UserId, OccurredAt = occurredAt,
                };
                db.Add(activity);
                await db.SaveChangesAsync(token);
                if (input.LeadId is { } lid && input.Direction == Direction.Outbound
                    && input.Kind is ActivityKind.Call or ActivityKind.Email or ActivityKind.Sms)
                    await leads.RecordFirstResponseAsync(lid, occurredAt, token);
                return new PipelineResult(PipelineOutcome.Ok, Id: activity.Id);
        }, ct);
    }

    /// <summary>
    /// A page of the customer's timeline, newest first, merging <see cref="Activity"/> and <see cref="Message"/> rows; null when the
    /// customer does not exist (404). Scope: see the class remarks; <paramref name="leadReadRooftops"/> filters lead- and
    /// opportunity-linked activities, <paramref name="customerReadRooftops"/> filters messages by their conversation's rooftop.
    /// <para>
    /// <b>Cursor.</b> Order is (time desc, id desc) over both sources. <paramref name="before"/> is a <see cref="TimelineCursor"/>: a bare
    /// timestamp means "strictly older"; the composite <c>{timestamp}_{id}</c> (what <see cref="TimelinePage.NextBefore"/> always
    /// carries) also continues through rows sharing that exact instant, so ties across the page boundary are neither skipped nor
    /// repeated. Ids are compared as .NET <see cref="Guid"/>s in memory (SQL Server orders uniqueidentifiers differently), so each
    /// source is read to a COMPLETE tie group at its boundary, then merged and cut in memory.
    /// </para>
    /// </summary>
    public async Task<TimelinePage?> TimelineAsync(
        Guid customerId, TimelineCursor? before, int take, IReadOnlySet<Guid> leadReadRooftops, IReadOnlySet<Guid> customerReadRooftops, CancellationToken ct)
    {
        if (take is < 1 or > MaxTake)
            throw new ArgumentOutOfRangeException(nameof(take));
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == customerId && !c.IsDeleted, ct))
            return null;

        var leadRooftops = leadReadRooftops.ToList();
        var customerRooftops = customerReadRooftops.ToList();
        var activities = db.Set<Activity>().AsNoTracking().Where(a => a.CustomerId == customerId && !a.IsDeleted
            && (a.LeadId == null || db.Set<Lead>().Any(l => l.Id == a.LeadId && leadRooftops.Contains(l.RooftopId)))
            && (a.OpportunityId == null || db.Set<Opportunity>().Any(o => o.Id == a.OpportunityId && leadRooftops.Contains(o.RooftopId))));
        var messages = from m in db.Set<Message>().AsNoTracking()
                       join c in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals c.Id
                       where c.CustomerId == customerId && !c.IsDeleted && !m.IsDeleted && (c.RooftopId == null || customerRooftops.Contains(c.RooftopId.Value))
                       select new { m, c.Channel };

        var activityRows = activities.Select(a => new Row
        {
            Type = "Activity", Id = a.Id, At = a.OccurredAt, ActivityKind = a.Kind, Direction = a.Direction, Outcome = a.Outcome,
            DurationSeconds = a.DurationSeconds, Body = a.Body, UserId = a.UserId, LeadId = a.LeadId, OpportunityId = a.OpportunityId,
        });
        // CRM daily work Task 3: a person's own message names them (the audit stamp of the request that queued it); no other message does.
        var messageRows = messages.Select(x => new Row
        {
            Type = "Message", Id = x.m.Id, At = x.m.SentAt, Direction = x.m.Direction, Body = x.m.Body, ConversationId = x.m.ConversationId,
            Channel = x.Channel, Subject = x.m.Subject, DeliveryStatus = x.m.DeliveryStatus,
            UserId = x.m.Direction == Direction.Outbound && x.m.Purpose == MessagePurpose.Conversational ? x.m.CreatedBy : null,
        });

        var rows = new List<Row>();
        rows.AddRange(await ReadSourceAsync(activityRows, before, take, ct));
        rows.AddRange(await ReadSourceAsync(messageRows, before, take, ct));

        var ordered = rows.OrderByDescending(r => r.At).ThenByDescending(r => r.Id).Take(take + 1).ToList();
        var hasMore = ordered.Count > take;
        var page = ordered.Take(take).ToList();
        // Who logged or wrote each row, and whom a showroom note names: one people-directory read for the page (CRM daily work Task 3).
        var names = await people.NamesAsync(db,
            [.. page.Select(r => r.UserId).OfType<Guid>().Concat(page.SelectMany(r => VisitNotes.PeopleIn(r.UserId, r.Outcome, r.Body)))], ct);
        var items = page.Select(r => new TimelineItem(
            r.Type, r.Id, DateTime.SpecifyKind(r.At, DateTimeKind.Utc), r.ActivityKind?.ToString(), r.Direction?.ToString(), r.Outcome, r.DurationSeconds,
            VisitNotes.Read(r.UserId, r.Outcome, r.Body, names), r.UserId, r.LeadId, r.OpportunityId, r.ConversationId, r.Channel?.ToString(), r.Subject, r.DeliveryStatus?.ToString(),
            r.UserId is { } u && names.TryGetValue(u, out var name) ? name : null)).ToList();
        return new TimelinePage(items, hasMore ? new TimelineCursor(items[^1].At, items[^1].Id).ToString() : null);
    }

    /// <summary>
    /// The rows of one source that can appear on the page: older than the cursor (at most <c>take + 1</c> of them plus the rest of the
    /// tie group at the last one), and the cursor instant's own rows that sort after the cursor id. The tie rows are few, so the id
    /// comparison runs in memory.
    /// </summary>
    private static async Task<List<Row>> ReadSourceAsync(IQueryable<Row> source, TimelineCursor? before, int take, CancellationToken ct)
    {
        var result = new List<Row>();
        var query = source;
        if (before is { } cursor)
        {
            var instant = cursor.At;
            query = source.Where(r => r.At < instant);
            if (cursor.Id is { } cursorId)
                result.AddRange((await source.Where(r => r.At == instant).ToListAsync(ct)).Where(r => r.Id.CompareTo(cursorId) < 0));
        }

        var older = await query.OrderByDescending(r => r.At).Take(take + 1).ToListAsync(ct);
        if (older.Count == take + 1)
        {
            var boundary = older[^1].At;
            var group = await query.Where(r => r.At == boundary).ToListAsync(ct);
            older = [.. older.Where(r => r.At > boundary), .. group];
        }

        result.AddRange(older);
        return result;
    }

    private sealed class Row
    {
        public string Type { get; set; } = "";
        public Guid Id { get; set; }
        public DateTime At { get; set; }
        public ActivityKind? ActivityKind { get; set; }
        public Direction? Direction { get; set; }
        public string? Outcome { get; set; }
        public int? DurationSeconds { get; set; }
        public string? Body { get; set; }
        public Guid? UserId { get; set; }
        public Guid? LeadId { get; set; }
        public Guid? OpportunityId { get; set; }
        public Guid? ConversationId { get; set; }
        public ContactChannel? Channel { get; set; }
        public string? Subject { get; set; }
        public DeliveryStatus? DeliveryStatus { get; set; }
    }
}
