using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// A customer waiting for a reply at a store (CRM daily work Task 5, design 6.7). <see cref="Channel"/> is the channel of their newest
/// message there (Sms or Email); <see cref="WaitingSince"/> its time (UTC); <see cref="OwnerUserId"/> whose reply it is (null: nobody, so the
/// store's <c>lead.assign</c> holders see it); <see cref="OpenLeadId"/> the customer's newest open lead at the store, if any. Ids only.
/// </summary>
public sealed record WaitingReply(Guid CustomerId, ContactChannel Channel, DateTime WaitingSince, Guid? OwnerUserId, Guid? OpenLeadId);

/// <summary>
/// "Waiting for a reply" (CRM daily work Task 5, design 6.7 made exact; rulings of 19 Dec 2026). One rule, used by the My day list
/// (<see cref="AtRooftopAsync"/>) and by the addressee of the inbound-message push (<see cref="OwnerAsync"/>), from the same queries, so the
/// toast and the list always agree. No read markers: everything is derived from stored messages, activities and leads.
/// <list type="bullet">
/// <item><b>The customer's newest message at the store</b>: the newest inbound <see cref="Message"/> in one of the customer's Sms or Email
/// conversations at the store (by <c>SentAt</c>, then id).</item>
/// <item><b>An answer</b> is (a) a message a person sent the customer from that store, on either channel: outbound,
/// <see cref="MessagePurpose.Conversational"/>, <c>CountsAsResponse</c>, with a sender (<c>CreatedBy</c>), not <see cref="DeliveryStatus.Failed"/>
/// (the dashboard's staff-message predicate); at its <c>SentAt</c>. Automated sales process steps, campaigns, reminders and other
/// transactional texts never answer. Or (b) an <see cref="Activity"/> a person logged for the customer (<c>UserId</c> set) of kind Call,
/// Email, Sms, Note or Visit, either direction, at ANY store (activities belong to the customer); at its <c>OccurredAt</c>. A completed
/// task and system notes (no user: send failures, opt-outs, intake comments, SLA notes) never answer; a lead status-change note does.</item>
/// <item><b>Waiting</b> while that newest message is strictly later than every answer (an answer at the same instant answers it), the
/// customer exists (not deleted), and the message is within <see cref="Window"/> of now (older unanswered replies are stale; the
/// conversation's <c>LastMessageAt</c>, never earlier than its newest message, is filtered too, so the store's index can be used).</item>
/// <item><b>Whose reply</b> (<see cref="OwnerAsync"/>, in order): when the customer has an open (New or Working) lead at the store, the
/// assignee of the newest one (by <c>ReceivedAt</c>, then id), or nobody when it has none (an open lead decides; no fall-through); only when
/// there is no open lead there, the sender of the newest answer MESSAGE from that store (activities have no store); else nobody. A person
/// who is not <see cref="UserStatus.Active"/> owns nothing (the reply is nobody's). <c>Customer.OwnerUserId</c> is not used.</item>
/// </list>
/// Neither method checks the caller's permissions: the caller has checked that the store is one of the person's (else 404).
/// </summary>
public static class ReplyWaiting
{
    /// <summary>How far back the store-wide list looks: a reply unanswered for longer is stale, not waiting (ruling Q2). The push ignores it.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(90);

    /// <summary>
    /// Whose reply it is at the store (see the type remarks): the newest open lead's assignee, or null when it has none; only when there is
    /// no open lead there, the person who last sent the customer a counted message from that store; else null. A person who is not Active
    /// gives null. No time window.
    /// </summary>
    public static async Task<Guid?> OwnerAsync(PlatformDbContext db, Guid customerId, Guid rooftopId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var row = await Candidates(db, rooftopId, db.Set<Customer>().Where(c => c.Id == customerId).Select(c => c.Id))
            .AsNoTracking().FirstOrDefaultAsync(ct);
        if (row?.Candidate is not { } candidate)
            return null;
        return (await ActiveAsync(db, [candidate], ct)).Contains(candidate) ? candidate : null;
    }

    /// <summary>
    /// Every customer waiting at the store (see the type remarks), oldest <see cref="WaitingReply.WaitingSince"/> first, then by customer id.
    /// Set-based: at most three database commands whatever the number of customers (the waiting rows, their owners by the same rule as
    /// <see cref="OwnerAsync"/> for the ids read, passed as one parameter, then which of those owners are Active).
    /// </summary>
    public static async Task<IReadOnlyList<WaitingReply>> AtRooftopAsync(PlatformDbContext db, Guid rooftopId, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(time);
        var cutoff = time.GetUtcNow().UtcDateTime - Window;

        // Per customer with a message at the store in the window: their newest message there (by time, then id), then the answer tests.
        var recent = InboundAt(db, rooftopId).Where(m => m.LastMessageAt >= cutoff && m.SentAt >= cutoff);
        var waiting =
            from id in recent.Select(m => m.CustomerId).Distinct()
            let sentAt = recent.Where(m => m.CustomerId == id).Max(m => m.SentAt)
            where db.Set<Customer>().Any(c => c.Id == id)
                  && !AnswersAt(db, rooftopId).Any(a => a.CustomerId == id && a.SentAt >= sentAt)
                  && !PersonActivities(db).Any(a => a.CustomerId == id && a.OccurredAt >= sentAt)
            select new WaitingRow
            {
                CustomerId = id,
                SentAt = sentAt,
                Channel = recent.Where(m => m.CustomerId == id).OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id)
                    .Select(m => m.Channel).First(),
            };

        var rows = await waiting.Select(w => new { w.CustomerId, w.Channel, w.SentAt }).AsNoTracking().ToListAsync(ct);
        if (rows.Count == 0)
            return [];
        // The waiting customers' ids as one JSON parameter, so the store-wide read above runs once (Task 5 review m2) and the owners are of
        // exactly the rows read (a customer answered in between still gets their owner).
        var ids = rows.Select(r => r.CustomerId).ToList();
        var owners = await Candidates(db, rooftopId, db.Set<Customer>().Where(c => EF.Parameter(ids).Contains(c.Id)).Select(c => c.Id))
            .AsNoTracking().ToDictionaryAsync(o => o.CustomerId, ct);

        var active = await ActiveAsync(db, [.. owners.Values.Where(o => o.Candidate is not null).Select(o => o.Candidate!.Value).Distinct()], ct);
        return [.. rows
            .Select(r =>
            {
                var o = owners.GetValueOrDefault(r.CustomerId);
                return new WaitingReply(r.CustomerId, r.Channel, DateTime.SpecifyKind(r.SentAt, DateTimeKind.Utc),
                    o?.Candidate is { } c && active.Contains(c) ? c : null, o?.OpenLeadId);
            })
            .OrderBy(r => r.WaitingSince).ThenBy(r => r.CustomerId)];
    }

    // ------------------------------------------------------------------ the shared pieces

    /// <summary>The customer's inbound messages in their Sms and Email conversations at the store.</summary>
    private static IQueryable<InboundRow> InboundAt(PlatformDbContext db, Guid rooftopId) =>
        from m in db.Set<Message>()
        join c in db.Set<Conversation>() on m.ConversationId equals c.Id
        where c.RooftopId == rooftopId && (c.Channel == ContactChannel.Sms || c.Channel == ContactChannel.Email) && m.Direction == Direction.Inbound
        select new InboundRow { CustomerId = c.CustomerId, Channel = c.Channel, SentAt = m.SentAt, Id = m.Id, LastMessageAt = c.LastMessageAt };

    /// <summary>Messages a person sent the customer from the store, on either channel, that did not fail (an answer, and the last sender).</summary>
    private static IQueryable<AnswerRow> AnswersAt(PlatformDbContext db, Guid rooftopId) =>
        from m in db.Set<Message>()
        join c in db.Set<Conversation>() on m.ConversationId equals c.Id
        where c.RooftopId == rooftopId && (c.Channel == ContactChannel.Sms || c.Channel == ContactChannel.Email)
              && m.Direction == Direction.Outbound && m.Purpose == MessagePurpose.Conversational && m.CountsAsResponse && m.CreatedBy != null
              && m.DeliveryStatus != DeliveryStatus.Failed
        select new AnswerRow { CustomerId = c.CustomerId, SentAt = m.SentAt, Id = m.Id, SenderId = m.CreatedBy };

    /// <summary>Contact a person logged for a customer, at any store: Call, Email, Sms, Note or Visit with a user.</summary>
    private static IQueryable<Activity> PersonActivities(PlatformDbContext db) =>
        db.Set<Activity>().Where(a => a.UserId != null && a.CustomerId != null
            && (a.Kind == ActivityKind.Call || a.Kind == ActivityKind.Email || a.Kind == ActivityKind.Sms || a.Kind == ActivityKind.Note
                || a.Kind == ActivityKind.Visit));

    /// <summary>
    /// For each of <paramref name="customerIds"/>: the newest open lead at the store and the person the rule names before the Active check
    /// (that lead's assignee when there is an open lead, else the last sender of an answer message from the store, else null).
    /// </summary>
    private static IQueryable<CandidateRow> Candidates(PlatformDbContext db, Guid rooftopId, IQueryable<Guid> customerIds) =>
        from id in customerIds
        let openLeadId = db.Set<Lead>()
            .Where(l => l.CustomerId == id && l.RooftopId == rooftopId && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working))
            .OrderByDescending(l => l.ReceivedAt).ThenByDescending(l => l.Id).Select(l => (Guid?)l.Id).FirstOrDefault()
        select new CandidateRow
        {
            CustomerId = id,
            OpenLeadId = openLeadId,
            Candidate = openLeadId != null
                ? db.Set<Lead>().Where(l => l.Id == openLeadId).Select(l => l.AssignedUserId).FirstOrDefault()
                : AnswersAt(db, rooftopId).Where(a => a.CustomerId == id).OrderByDescending(a => a.SentAt).ThenByDescending(a => a.Id)
                    .Select(a => a.SenderId).FirstOrDefault(),
        };

    /// <summary>Which of <paramref name="userIds"/> are Active people of the dealership (one query; none for an empty set).</summary>
    private static async Task<HashSet<Guid>> ActiveAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0)
            return [];
        return [.. await db.Set<User>().AsNoTracking().Where(u => userIds.Contains(u.Id) && u.Status == UserStatus.Active).Select(u => u.Id).ToListAsync(ct)];
    }

    private sealed class InboundRow
    {
        public Guid CustomerId { get; init; }
        public ContactChannel Channel { get; init; }
        public DateTime SentAt { get; init; }
        public Guid Id { get; init; }
        public DateTime? LastMessageAt { get; init; }
    }

    private sealed class WaitingRow
    {
        public Guid CustomerId { get; init; }
        public ContactChannel Channel { get; init; }
        public DateTime SentAt { get; init; }
    }

    private sealed class AnswerRow
    {
        public Guid CustomerId { get; init; }
        public DateTime SentAt { get; init; }
        public Guid Id { get; init; }
        public Guid? SenderId { get; init; }
    }

    private sealed class CandidateRow
    {
        public Guid CustomerId { get; init; }
        public Guid? OpenLeadId { get; init; }
        public Guid? Candidate { get; init; }
    }
}
