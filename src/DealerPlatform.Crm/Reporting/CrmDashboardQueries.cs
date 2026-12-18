using DealerPlatform.Caching;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Reporting;

public sealed record CrmDashboard(
    int Leads, int Duplicates, FirstResponseStats FirstResponse, AppointmentStats Appointments, int Sold, int Lost, decimal CloseRatePercent,
    IReadOnlyList<SourceStats> BySource, IReadOnlyList<SalespersonStats> BySalesperson);

/// <param name="MedianMinutes">Null when no lead in range has a first response.</param>
/// <param name="AverageMinutes">Null when no lead in range has a first response.</param>
public sealed record FirstResponseStats(decimal? MedianMinutes, decimal? AverageMinutes, decimal WithinSlaPercent, int NoResponse);

public sealed record AppointmentStats(int Set, int Shown, decimal ShowRatePercent);

public sealed record SourceStats(Guid LeadSourceId, string Name, int Leads, int Sold);

public sealed record SalespersonStats(Guid UserId, string DisplayName, int Leads, int Calls, int Emails, int Texts, int AppointmentsSet, int Sold);

/// <summary>
/// The manager dashboard (Plan 3 Task 17) for one rooftop over rooftop-local dates <c>from..to</c> (inclusive), converted with
/// <see cref="RooftopClock.DayRange(TimeZoneInfo, DateOnly, DateOnly)"/> into the half-open UTC range <c>[start, end)</c>. Reads only
/// through <see cref="ReportingDbContext"/> (read-only, untracked, RLS as the scope's tenant); the caller has checked the rooftop
/// against the user's <c>report.read</c> scope. Only projected numbers and ids come back from SQL, never entities; nothing is logged.
/// <list type="bullet">
/// <item><b>Leads</b>: <c>ReceivedAt</c> in range at the rooftop. A duplicate is a lead whose <c>Status</c> is <c>Duplicate</c> (how
/// lead processing marks one, Task 7; staff moving it to <c>Working</c> un-marks it). <c>leads</c> excludes duplicates;
/// <c>duplicates</c> counts them.</item>
/// <item><b>First response</b>: per non-duplicate lead, <c>FirstResponseAt − ReceivedAt</c> in raw minutes (no business hours; final review
/// C2, ruling R13: for a lead released from Held, <c>FirstResponseAt − ReleasedAt</c>, its clock started at release). A
/// negative value is clamped to 0: a contact logged before the lead arrived (for example a call already under way when the web lead
/// came in) counts as an immediate response. Median and average over leads with a response, computed here;
/// <c>withinSla</c> = minutes ≤ the rooftop's SLA in effect now (<see cref="LeadProcessor.ResponseSla"/>), over leads with a response;
/// <c>noResponse</c> = non-duplicate leads without one.</item>
/// <item><b>Appointments</b>: <c>CreatedAt</c> in range at the rooftop; <c>shown</c> = those now <c>Showed</c>.</item>
/// <item><b>Sold / lost</b>: opportunities at the rooftop whose <c>ClosedAt</c> is in range and whose stage is <c>Sold</c> / <c>Lost</c>.</item>
/// <item><b>By source</b>: sources with at least one non-duplicate lead in range; <c>sold</c> = sold opportunities in range whose lead
/// came from that source (opportunities without a lead count in no source). Leads descending, then name.</item>
/// <item><b>By salesperson</b>: every user with a non-zero metric; <c>leads</c> by current <c>AssignedUserId</c>; <c>appointmentsSet</c>
/// by the appointment's creator (<c>CreatedBy</c>, the audit column), else, when no creator was recorded (made by a job or the
/// system), its assigned <c>UserId</c>; <c>sold</c> by the opportunity's <c>SalespersonId</c> (the owner at close: neither
/// opportunity assignment, which refuses <c>Sold</c>/<c>Lost</c>, nor the lead-assignment cascade, which skips them, moves a closed
/// opportunity). <c>calls</c>/<c>emails</c>/<c>texts</c> = staff <see cref="Activity"/>
/// rows of kind Call/Email/Sms (any direction) by <c>UserId</c>, <c>OccurredAt</c> in range, belonging to the rooftop (through their
/// lead, else their opportunity, else the customer's primary rooftop), PLUS staff-sent outbound <see cref="Message"/>s (Email/Sms) by
/// sender (<c>CreatedBy</c>), <c>SentAt</c> in range, in a conversation at the rooftop. Sending a message writes no Email/Sms activity
/// (only system notes without a direction), so the two sources never overlap. A staff send is <c>Conversational</c>, counts as a
/// response, has a creator and did not fail: automated process steps, reminders, campaigns and inbound messages never count.
/// <b>Inbound asymmetry:</b> a staff-logged INBOUND call, email or text activity counts for the user who logged it (they handled the
/// contact), but an inbound <see cref="Message"/> never counts (it has no staff sender). Sold descending, then leads descending, then
/// display name (case-insensitive, then ordinal), then user id.</item>
/// </list>
/// Percentages are <c>100 × numerator / denominator</c>, 0 when the denominator is 0; minutes and percentages are rounded to one decimal,
/// half away from zero. Scoped.
/// </summary>
public sealed class CrmDashboardQueries(ReportingDbContext db, RooftopClock clock, ITenantSettingsCache settings, PeopleDirectory directory)
{
    /// <summary>Longest range, counted inclusive.</summary>
    public const int MaxRangeDays = 366;

    public static readonly DateOnly MinDate = new(1900, 1, 1);
    public static readonly DateOnly MaxDate = new(9998, 12, 31);

    public async Task<CrmDashboard> GetAsync(Guid rooftopId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from || to.DayNumber - from.DayNumber + 1 > MaxRangeDays || from < MinDate || to > MaxDate)
            throw new ArgumentOutOfRangeException(nameof(to), "The range must be 1..366 days between 1900-01-01 and 9998-12-31.");
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The dashboard needs a tenant context.");
        var (start, end) = await clock.DayRangeAsync(rooftopId, from, to, ct);
        var sla = LeadProcessor.ResponseSla(await settings.GetAsync(tenantId, ct), rooftopId, out _);

        // One small projection per source; SQL never returns entities. The context runs one query at a time.
        var leads = await db.Set<Lead>().AsNoTracking()
            .Where(l => l.RooftopId == rooftopId && l.ReceivedAt >= start && l.ReceivedAt < end)
            .Select(l => new LeadRow(l.Status == LeadStatus.Duplicate, l.LeadSourceId, l.AssignedUserId, l.ReleasedAt ?? l.ReceivedAt, l.FirstResponseAt))
            .ToListAsync(ct);

        var appointments = await db.Set<Appointment>().AsNoTracking()
            .Where(a => a.RooftopId == rooftopId && a.CreatedAt >= start && a.CreatedAt < end)
            .Select(a => new AppointmentRow(a.Status == AppointmentStatus.Showed, a.CreatedBy ?? a.UserId))
            .ToListAsync(ct);

        var closed = await (
                from o in db.Set<Opportunity>().AsNoTracking()
                where o.RooftopId == rooftopId && o.ClosedAt >= start && o.ClosedAt < end
                      && (o.Stage == OpportunityStage.Sold || o.Stage == OpportunityStage.Lost)
                join l in db.Set<Lead>().AsNoTracking() on o.LeadId equals (Guid?)l.Id into lj
                from l in lj.DefaultIfEmpty()
                select new ClosedRow(o.Stage == OpportunityStage.Sold, o.SalespersonId, l == null ? null : (Guid?)l.LeadSourceId))
            .ToListAsync(ct);

        var activities = await db.Set<Activity>().AsNoTracking()
            .Where(a => a.UserId != null && a.OccurredAt >= start && a.OccurredAt < end
                && (a.Kind == ActivityKind.Call || a.Kind == ActivityKind.Email || a.Kind == ActivityKind.Sms)
                && ((a.LeadId != null && db.Set<Lead>().Any(l => l.Id == a.LeadId && l.RooftopId == rooftopId))
                    || (a.LeadId == null && a.OpportunityId != null && db.Set<Opportunity>().Any(o => o.Id == a.OpportunityId && o.RooftopId == rooftopId))
                    || (a.LeadId == null && a.OpportunityId == null && db.Set<Customer>().Any(c => c.Id == a.CustomerId && c.PrimaryRooftopId == rooftopId))))
            .GroupBy(a => new { a.UserId, a.Kind })
            .Select(g => new { g.Key.UserId, g.Key.Kind, Count = g.Count() })
            .ToListAsync(ct);

        var messages = await (
                from m in db.Set<Message>().AsNoTracking()
                join c in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals c.Id
                where c.RooftopId == rooftopId && m.SentAt >= start && m.SentAt < end && m.Direction == Direction.Outbound
                      && m.Purpose == MessagePurpose.Conversational && m.CountsAsResponse && m.CreatedBy != null
                      && m.DeliveryStatus != DeliveryStatus.Failed
                      && (c.Channel == ContactChannel.Email || c.Channel == ContactChannel.Sms)
                group m by new { m.CreatedBy, c.Channel } into g
                select new { g.Key.CreatedBy, g.Key.Channel, Count = g.Count() })
            .ToListAsync(ct);

        var live = leads.Where(l => !l.Duplicate).ToList();
        var minutes = live.Where(l => l.FirstResponseAt is not null)
            .Select(l => Math.Max(0m, (decimal)(l.FirstResponseAt!.Value - l.ClockStart).Ticks / TimeSpan.TicksPerMinute))
            .Order().ToList();
        var slaMinutes = (decimal)sla.TotalMinutes;
        var firstResponse = new FirstResponseStats(
            minutes.Count == 0 ? null : Round(Median(minutes)),
            minutes.Count == 0 ? null : Round(minutes.Average()),
            Percent(minutes.Count(m => m <= slaMinutes), minutes.Count),
            live.Count(l => l.FirstResponseAt is null));

        var shown = appointments.Count(a => a.Showed);
        var sold = closed.Count(o => o.Sold);
        var lost = closed.Count - sold;

        var soldBySource = closed.Where(o => o.Sold && o.LeadSourceId is not null).GroupBy(o => o.LeadSourceId!.Value).ToDictionary(g => g.Key, g => g.Count());
        var leadsBySource = live.GroupBy(l => l.LeadSourceId).ToDictionary(g => g.Key, g => g.Count());
        var sourceIds = leadsBySource.Keys.ToList();
        var sourceNames = sourceIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<LeadSource>().IgnoreQueryFilters().AsNoTracking().Where(s => sourceIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Name }).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var bySource = leadsBySource
            .Select(kv => new SourceStats(kv.Key, sourceNames.GetValueOrDefault(kv.Key, ""), kv.Value, soldBySource.GetValueOrDefault(kv.Key)))
            .OrderByDescending(s => s.Leads).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.LeadSourceId)
            .ToList();

        var people = new Dictionary<Guid, Tally>();
        Tally For(Guid id) => people.TryGetValue(id, out var t) ? t : people[id] = new Tally();
        foreach (var l in live.Where(l => l.AssignedUserId is not null))
            For(l.AssignedUserId!.Value).Leads++;
        foreach (var a in appointments.Where(a => a.SetBy is not null))
            For(a.SetBy!.Value).AppointmentsSet++;
        foreach (var o in closed.Where(o => o.Sold && o.SalespersonId is not null))
            For(o.SalespersonId!.Value).Sold++;
        var contacts = activities
            .Select(a => new ContactCount(a.UserId!.Value, a.Kind switch { ActivityKind.Call => ContactKind.Call, ActivityKind.Email => ContactKind.Email, _ => ContactKind.Text }, a.Count))
            .Concat(messages.Select(m => new ContactCount(m.CreatedBy!.Value, m.Channel == ContactChannel.Email ? ContactKind.Email : ContactKind.Text, m.Count)));
        foreach (var x in contacts)
        {
            var t = For(x.UserId);
            switch (x.Kind)
            {
                case ContactKind.Call: t.Calls += x.Count; break;
                case ContactKind.Email: t.Emails += x.Count; break;
                default: t.Texts += x.Count; break;
            }
        }

        var userIds = people.Keys.ToList();
        // Names through the people directory (one read; the order below is unchanged: only the source of the names moved). An unreachable
        // key-encryption key (past the key cache) answers 503 through the global handler; accepted.
        var names = userIds.Count == 0 ? new Dictionary<Guid, string>() : await directory.NamesOfAsync(db, userIds, ct);
        var bySalesperson = people
            .Select(kv => new SalespersonStats(kv.Key, names.GetValueOrDefault(kv.Key, ""), kv.Value.Leads, kv.Value.Calls, kv.Value.Emails,
                kv.Value.Texts, kv.Value.AppointmentsSet, kv.Value.Sold))
            .OrderByDescending(p => p.Sold).ThenByDescending(p => p.Leads)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.DisplayName, StringComparer.Ordinal).ThenBy(p => p.UserId)
            .ToList();

        return new CrmDashboard(
            live.Count, leads.Count - live.Count, firstResponse,
            new AppointmentStats(appointments.Count, shown, Percent(shown, appointments.Count)),
            sold, lost, Percent(sold, live.Count), bySource, bySalesperson);
    }

    /// <summary>Median of an ascending, non-empty list (the mean of the two middle values when the count is even).</summary>
    internal static decimal Median(IReadOnlyList<decimal> sorted)
    {
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    internal static decimal Round(decimal value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);

    internal static decimal Percent(int numerator, int denominator) => denominator == 0 ? 0m : Round(100m * numerator / denominator);

    /// <summary><see cref="ClockStart"/>: when the lead's first-response clock started (its release for a lead released from Held, else its arrival).</summary>
    private sealed record LeadRow(bool Duplicate, Guid LeadSourceId, Guid? AssignedUserId, DateTime ClockStart, DateTime? FirstResponseAt);

    /// <param name="SetBy">The creator (<c>CreatedBy</c>), else the appointment's assigned <c>UserId</c>.</param>
    private sealed record AppointmentRow(bool Showed, Guid? SetBy);

    private sealed record ClosedRow(bool Sold, Guid? SalespersonId, Guid? LeadSourceId);

    private enum ContactKind { Call, Email, Text }

    private sealed record ContactCount(Guid UserId, ContactKind Kind, int Count);

    private sealed class Tally
    {
        public int Leads;
        public int Calls;
        public int Emails;
        public int Texts;
        public int AppointmentsSet;
        public int Sold;
    }
}
