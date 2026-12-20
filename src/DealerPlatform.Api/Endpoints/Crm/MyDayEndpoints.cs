using System.Globalization;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>One My day list (<see cref="MyDayEndpoints"/>): at most <see cref="MyDayEndpoints.Cap"/> items, and how many there are in all.</summary>
public sealed record MyDayList<T>(IReadOnlyList<T> Items, int Total);

/// <summary>A new lead assigned to me that nobody has answered; <see cref="WaitingSince"/> is when it was released from hold, else received (UTC).</summary>
public sealed record MyDayLead(Guid LeadId, Guid CustomerId, string? CustomerDisplayName, string LeadSourceName, string Type, DateTime WaitingSince);

/// <summary>
/// A customer waiting for a reply at the store (<see cref="ReplyWaiting"/>): the channel and time (UTC) of their newest message there, and
/// <see cref="LeadId"/>, the customer's newest OPEN lead at the store (null when there is none), which is not always the lead whose
/// assignee owns the reply.
/// </summary>
public sealed record MyDayReply(Guid CustomerId, string? CustomerDisplayName, string Channel, DateTime WaitingSince, Guid? LeadId);

/// <summary>
/// The signed-in person's day at a store (<see cref="MyDayEndpoints"/>). <see cref="Today"/>, <see cref="Tasks"/> and
/// <see cref="Appointments"/> are null when the store has no time zone (or an unknown one); <see cref="Unowned"/> is null unless the person
/// holds <c>lead.assign</c> at the store.
/// </summary>
public sealed record MyDay(string? Today, MyDayList<MyDayLead> NewLeads, MyDayList<MyDayReply> Waiting, MyDayList<TaskEndpoints.TaskItem>? Tasks,
    MyDayList<AppointmentEndpoints.AppointmentItem>? Appointments, MyDayList<MyDayReply>? Unowned);

/// <summary>
/// <c>GET /api/crm/my-day?rooftopId=</c> (CRM daily work Task 6, design 5.2 screen 1 and 6.6): the salesperson's landing lists, each at most
/// <see cref="Cap"/> items with its total. <c>lead.read</c> at the store: the filter checks it at any store (403 with none), the handler checks
/// the store (404 outside it); a missing or malformed store id is 400.
/// <list type="bullet">
/// <item><b>New leads</b>: leads at the store, New, assigned to me, with no first response; oldest first by release, else arrival.</item>
/// <item><b>Waiting</b>: <see cref="ReplyWaiting.AtRooftopAsync"/> rows at the store that are mine; oldest first.</item>
/// <item><b>Tasks</b>: my Open tasks that I can see at every store (<see cref="TaskService.Visible"/>: own tasks on leads and
/// opportunities at stores where I read leads, and own customer-only tasks; the store selector does not narrow them, design 5.1), due
/// before the end of the selected store's today, so overdue ones too; soonest due first.</item>
/// <item><b>Appointments</b>: mine at the store starting within its today, not Cancelled; by start.</item>
/// <item><b>Unowned</b>: replies at the store nobody owns, only for a person with <c>lead.assign</c> there; otherwise null.</item>
/// </list>
/// "Today" is the store's local date from the injected clock. A store with no time zone, or a value that is not a known zone (its own
/// setting, else the dealership's, as <c>/api/me</c>), answers <c>today</c>, <c>tasks</c> and <c>appointments</c> null and the other lists as usual. People's names are read once
/// for the whole answer (every person named is the caller); while the key that protects them cannot be reached they read "Name unavailable".
/// Read only. The handler logs nothing; while the key is unreachable the names reader logs one Warning line (no personal data).
/// </summary>
public static class MyDayEndpoints
{
    public const int Cap = 10;

    public static IEndpointRouteBuilder MapMyDayEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/crm/my-day", GetAsync).RequirePermission("lead.read")
            .Documented().WithName("getMyDay").WithTags(OpenApiSetup.CrmTag).Produces<MyDay>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your lead.read rooftops (problem type not-found).");
        return app;
    }

    private static async Task<IResult> GetAsync(
        string? rooftopId, PlatformDbContext db, IRooftopScope scope, RooftopClock clock, TimeProvider time, TaskService taskService,
        ICrmPeopleNames people, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var rooftop = CrmLookupEndpoints.Rooftop(rooftopId, errors);
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        if (!scope.AllowedRooftops("lead.read").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var me = db.Tenant.UserId ?? Guid.Empty;
        var now = time.GetUtcNow().UtcDateTime;
        var zone = await clock.TryZoneForAsync(rooftop, ct);

        // New leads: count, then the first page.
        var leads = db.Set<Lead>().AsNoTracking()
            .Where(l => l.RooftopId == rooftop && l.Status == LeadStatus.New && l.AssignedUserId == me && l.FirstResponseAt == null);
        var leadTotal = await leads.CountAsync(ct);
        var leadRows = leadTotal == 0
            ? []
            : await leads.OrderBy(l => l.ReleasedAt ?? l.ReceivedAt).ThenBy(l => l.Id).Take(Cap)
                .Select(l => new { l.Id, l.CustomerId, l.LeadSourceId, l.Type, Since = l.ReleasedAt ?? l.ReceivedAt }).ToListAsync(ct);

        // Waiting replies: one store-wide read, split by owner.
        var replies = await ReplyWaiting.AtRooftopAsync(db, rooftop, time, ct);
        var mine = replies.Where(r => r.OwnerUserId == me).ToList();
        var unowned = scope.AllowedRooftops("lead.assign").Contains(rooftop) ? replies.Where(r => r.OwnerUserId is null).ToList() : null;

        // Tasks and appointments need the store's day.
        IReadOnlyList<CrmTask> taskRows = [];
        var taskTotal = 0;
        List<Appointment> appointmentRows = [];
        var appointmentTotal = 0;
        string? today = null;
        if (zone is not null)
        {
            var date = DateOnly.FromDateTime(RooftopClock.ToLocal(zone, now));
            today = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (start, end) = RooftopClock.DayRange(zone, date, date);

            (taskRows, taskTotal) = await taskService.ListAsync(
                TaskEndpoints.Actor(db, scope), new TaskListFilter(me, TaskStatus.Open, end, null, null), 1, Cap, ct);

            var appointments = db.Set<Appointment>().AsNoTracking().Where(a => a.RooftopId == rooftop && a.UserId == me
                && a.ScheduledStart >= start && a.ScheduledStart < end && a.Status != AppointmentStatus.Cancelled);
            appointmentTotal = await appointments.CountAsync(ct);
            if (appointmentTotal > 0)
                appointmentRows = await appointments.OrderBy(a => a.ScheduledStart).ThenBy(a => a.Id).Take(Cap).ToListAsync(ct);
        }

        // Names: people once for the whole answer; customers of the lead and reply rows once; sources once.
        var names = await people.NamesAsync(db, [.. TaskEndpoints.PersonIds(taskRows).Concat(AppointmentEndpoints.PersonIds(appointmentRows)).Distinct()], ct);
        var shownMine = mine.Take(Cap).ToList();
        var shownUnowned = unowned?.Take(Cap).ToList() ?? [];
        var customers = await CustomerNames.OfAsync(
            db, [.. leadRows.Select(l => l.CustomerId).Concat(shownMine.Select(r => r.CustomerId)).Concat(shownUnowned.Select(r => r.CustomerId))], ct);
        var sources = await LeadEndpoints.SourceNamesAsync(db, [.. leadRows.Select(l => l.LeadSourceId)], ct);

        MyDayReply Reply(WaitingReply r) => new(r.CustomerId, customers.GetValueOrDefault(r.CustomerId), r.Channel.ToString(), r.WaitingSince, r.OpenLeadId);

        var newLeads = new MyDayList<MyDayLead>([.. leadRows.Select(l => new MyDayLead(l.Id, l.CustomerId, customers.GetValueOrDefault(l.CustomerId),
            sources.GetValueOrDefault(l.LeadSourceId, ""), l.Type.ToString(), DateTime.SpecifyKind(l.Since, DateTimeKind.Utc)))], leadTotal);
        return TypedResults.Ok(new MyDay(
            today,
            newLeads,
            new MyDayList<MyDayReply>([.. shownMine.Select(Reply)], mine.Count),
            zone is null ? null : new MyDayList<TaskEndpoints.TaskItem>(await TaskEndpoints.ItemsAsync(db, names, taskRows, ct), taskTotal),
            zone is null ? null : new MyDayList<AppointmentEndpoints.AppointmentItem>(await AppointmentEndpoints.ItemsAsync(db, names, appointmentRows, ct), appointmentTotal),
            unowned is null ? null : new MyDayList<MyDayReply>([.. shownUnowned.Select(Reply)], unowned.Count)));
    }
}
