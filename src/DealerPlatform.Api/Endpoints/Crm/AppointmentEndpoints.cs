using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/appointments</c> (Plan 3 Task 15). Rooftop-owned: a rooftop (or an appointment's rooftop) outside the caller's rooftops for the
/// route's permission is 404. No route value is named <c>rooftopId</c>, so <c>RequirePermission</c> checks "the permission at any
/// rooftop" and every handler checks the exact rooftop with <see cref="IRooftopScope"/>. Times are UTC. Bodies never reach the logs.
/// <list type="bullet">
/// <item><c>POST /api/appointments {rooftopId, customerId, type, scheduledStart, scheduledEnd, userId?, notes?, allowOverlap?}</c>
/// (<c>appointment.write</c>) → 201 <c>{id}</c> with the ETag. 409 <c>overlap</c>; <c>allowOverlap</c> needs <c>lead.assign</c> at the
/// rooftop (403). Rules on <see cref="AppointmentService"/>.</item>
/// <item><c>GET /api/appointments?rooftopId=&amp;userId=&amp;customerId=&amp;from=&amp;to=&amp;page=&amp;pageSize=</c> and <c>GET /api/appointments/{id}</c>
/// (<c>lead.read</c>): <c>from</c>/<c>to</c> bound <c>scheduledStart</c> (<c>[from, to)</c>); oldest first. The detail carries the ETag.</item>
/// <item><c>PATCH /api/appointments/{id} {scheduledStart?, scheduledEnd?, userId?, notes?, allowOverlap?}</c> (<c>appointment.write</c>,
/// <c>If-Match</c>) → 204 with the new ETag; 409 <c>invalid-status</c> for Cancelled, Showed and NoShow appointments.</item>
/// <item><c>POST /api/appointments/{id}/status {status}</c> (<c>appointment.write</c>, <c>If-Match</c>: 428 / 412) → 204 with the new ETag; 409
/// <c>invalid-transition</c> outside the table (<see cref="AppointmentService.IsAllowedTransition"/>).</item>
/// </list>
/// Rows name the customer and the person the appointment is with (CRM daily work Task 3): one customer query and one
/// <see cref="ICrmPeopleNames"/> read per answer (<see cref="ItemsAsync"/>, which My day reuses with names it read once for all its rows).
/// </summary>
public static class AppointmentEndpoints
{
    public sealed record CreateRequest(
        Guid? RooftopId, Guid? CustomerId, string? Type, DateTime? ScheduledStart, DateTime? ScheduledEnd, Guid? UserId, string? Notes, bool? AllowOverlap);

    public sealed record CreateResponse(Guid Id);

    public sealed record PatchRequest(DateTime? ScheduledStart, DateTime? ScheduledEnd, Guid? UserId, string? Notes, bool? AllowOverlap);

    public sealed record StatusRequest(string? Status);

    public sealed record AppointmentItem(
        Guid Id, Guid RooftopId, Guid CustomerId, string Type, DateTime ScheduledStart, DateTime ScheduledEnd, Guid? UserId, string Status,
        string? Notes, DateTime? ReminderDueAt, DateTime? ReminderSentAt, string RowVersion, string? CustomerDisplayName, string? UserDisplayName);

    public static IEndpointRouteBuilder MapAppointmentEndpoints(this IEndpointRouteBuilder app)
    {
        var appointments = app.MapGroup("/api/appointments");
        // CRM daily work Task 1: documented for the screens.
        const string overlap = "The person has another appointment at that time (problem type overlap)";
        appointments.MapPost("", CreateAsync).RequirePermission(AppointmentService.WritePermission)
            .Documented().WithName("createAppointment").WithTags(OpenApiSetup.CrmTag).Produces<CreateResponse>(StatusCodes.Status201Created)
            .WithETag(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your appointment.write rooftops, or the customer was not found (problem type not-found).")
            .WithProblem(StatusCodes.Status409Conflict, overlap + ".");
        appointments.MapGet("", ListAsync).RequirePermission("lead.read")
            .Documented().WithName("listAppointments").WithTags(OpenApiSetup.CrmTag).Produces<LeadEndpoints.PagedResult<AppointmentItem>>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftopId filter names a rooftop outside your lead.read rooftops (problem type not-found).");
        appointments.MapGet("/{id:guid}", GetAsync).RequirePermission("lead.read")
            .Documented().WithName("getAppointment").WithTags(OpenApiSetup.CrmTag).Produces<AppointmentItem>().WithETag(StatusCodes.Status200OK);
        appointments.MapPatch("/{id:guid}", PatchAsync).RequirePermission(AppointmentService.WritePermission)
            .Documented().WithName("updateAppointment").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, overlap + ", or the appointment is Cancelled, Showed or NoShow (problem type invalid-status).");
        appointments.MapPost("/{id:guid}/status", StatusAsync).RequirePermission(AppointmentService.WritePermission)
            .Documented().WithName("changeAppointmentStatus").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The move is not allowed from the appointment's current status (problem type invalid-transition).");
        return app;
    }

    private static async Task<IResult> CreateAsync(
        CreateRequest body, HttpResponse response, AppointmentService appointments, IRooftopScope scope, CancellationToken ct)
    {
        if (body.RooftopId is not { } rooftopId)
            return PipelineHttp.Invalid(new() { ["rooftopId"] = "Required." });
        if (!scope.AllowedRooftops(AppointmentService.WritePermission).Contains(rooftopId))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.CustomerId is null)
            errors["customerId"] = "Required.";
        var type = PipelineHttp.ParseEnum<AppointmentType>(body.Type);
        if (type is null)
            errors["type"] = $"Must be one of {string.Join(", ", Enum.GetNames<AppointmentType>())}.";
        if (body.ScheduledStart is null)
            errors["scheduledStart"] = "Required.";
        if (body.ScheduledEnd is null)
            errors["scheduledEnd"] = "Required.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var result = await appointments.CreateAsync(
            new NewAppointment(rooftopId, body.CustomerId!.Value, type!.Value, body.ScheduledStart!.Value, body.ScheduledEnd!.Value, body.UserId,
                body.Notes, body.AllowOverlap ?? false),
            scope.AllowedRooftops("lead.assign"), ct);
        if (result.Outcome != AppointmentOutcome.Ok)
            return Problem(result);
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.Created($"/api/appointments/{result.Id}", new CreateResponse(result.Id!.Value));
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, Guid? userId, Guid? customerId, DateTime? from, DateTime? to, int? page, int? pageSize, PlatformDbContext db,
        IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = page ?? 1;
        var size = pageSize ?? LeadEndpoints.DefaultPageSize;
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > LeadEndpoints.MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {LeadEndpoints.MaxPageSize}.";
        var fromUtc = from is { } f ? AppointmentService.ToStoredUtc(f) : (DateTime?)null;
        var toUtc = to is { } t ? AppointmentService.ToStoredUtc(t) : (DateTime?)null;
        if (fromUtc is { } lo && toUtc is { } hi && hi < lo)
            errors["to"] = "Must not be before from.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = scope.AllowedRooftops("lead.read").ToList();
        if (rooftopId is { } only && !allowed.Contains(only))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var query = db.Set<Appointment>().AsNoTracking().Where(a => allowed.Contains(a.RooftopId));
        if (rooftopId is { } r)
            query = query.Where(a => a.RooftopId == r);
        if (userId is { } u)
            query = query.Where(a => a.UserId == u);
        if (customerId is { } c)
            query = query.Where(a => a.CustomerId == c);
        if (fromUtc is { } start)
            query = query.Where(a => a.ScheduledStart >= start);
        if (toUtc is { } end)
            query = query.Where(a => a.ScheduledStart < end);

        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(a => a.ScheduledStart).ThenBy(a => a.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return TypedResults.Ok(new LeadEndpoints.PagedResult<AppointmentItem>(await ItemsAsync(db, people, rows, ct), p, size, total));
    }

    private static async Task<IResult> GetAsync(
        Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var a = await db.Set<Appointment>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (a is null || !scope.AllowedRooftops("lead.read").Contains(a.RooftopId))
            return PipelineHttp.NotFound("The appointment was not found.");
        var item = (await ItemsAsync(db, people, [a], ct))[0];
        IfMatch.SetETag(response, a.RowVersion);
        return TypedResults.Ok(item);
    }

    private static async Task<IResult> PatchAsync(
        Guid id, PatchRequest body, HttpRequest request, HttpResponse response, AppointmentService appointments, IRooftopScope scope,
        CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var result = await appointments.UpdateAsync(id, rowVersion,
            new AppointmentChanges(body.ScheduledStart, body.ScheduledEnd, body.UserId, body.Notes, body.AllowOverlap ?? false),
            scope.AllowedRooftops(AppointmentService.WritePermission), scope.AllowedRooftops("lead.assign"), ct);
        return Answer(result, response);
    }

    private static async Task<IResult> StatusAsync(
        Guid id, StatusRequest body, HttpRequest request, HttpResponse response, AppointmentService appointments, IRooftopScope scope,
        CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (PipelineHttp.ParseEnum<AppointmentStatus>(body.Status) is not { } to)
            return PipelineHttp.Invalid(new() { ["status"] = $"Must be one of {string.Join(", ", Enum.GetNames<AppointmentStatus>())}." });
        var result = await appointments.ChangeStatusAsync(id, rowVersion, to, scope.AllowedRooftops(AppointmentService.WritePermission), ct);
        return Answer(result, response);
    }

    /// <summary>The people <paramref name="rows"/> name (whom each appointment is with), for one <see cref="ICrmPeopleNames"/> read by the caller.</summary>
    internal static IEnumerable<Guid> PersonIds(IReadOnlyList<Appointment> rows) =>
        rows.Where(a => a.UserId is not null).Select(a => a.UserId!.Value).Distinct();

    /// <summary>
    /// The rows of <paramref name="rows"/> with <paramref name="names"/> already read (they must cover <see cref="PersonIds"/>), so an answer
    /// combining several kinds of rows reads the people directory once. Makes one customer query (none for no rows).
    /// </summary>
    internal static async Task<IReadOnlyList<AppointmentItem>> ItemsAsync(
        PlatformDbContext db, IReadOnlyDictionary<Guid, string> names, IReadOnlyList<Appointment> rows, CancellationToken ct)
    {
        var customers = await CustomerNames.OfAsync(db, [.. rows.Select(a => a.CustomerId)], ct);
        return [.. rows.Select(a => new AppointmentItem(a.Id, a.RooftopId, a.CustomerId, a.Type.ToString(), a.ScheduledStart, a.ScheduledEnd, a.UserId,
            a.Status.ToString(), a.Notes, a.ReminderDueAt, a.ReminderSentAt, Convert.ToBase64String(a.RowVersion),
            customers.GetValueOrDefault(a.CustomerId), LeadEndpoints.NameOf(names, a.UserId)))];
    }

    private static async Task<IReadOnlyList<AppointmentItem>> ItemsAsync(
        PlatformDbContext db, ICrmPeopleNames people, IReadOnlyList<Appointment> rows, CancellationToken ct) =>
        await ItemsAsync(db, await people.NamesAsync(db, [.. PersonIds(rows)], ct), rows, ct);

    private static IResult Answer(AppointmentResult result, HttpResponse response)
    {
        if (result.Outcome != AppointmentOutcome.Ok)
            return Problem(result);
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.NoContent();
    }

    private static IResult Problem(AppointmentResult result) => result.Outcome switch
    {
        AppointmentOutcome.NotFound => PipelineHttp.NotFound(result.NotFoundTitle ?? "The appointment was not found."),
        AppointmentOutcome.Invalid => PipelineHttp.Invalid(result.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal)),
        AppointmentOutcome.Overlap => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Overlap,
            "The user already has an appointment at that time.", "Pick another time or user, or override with lead.assign."),
        AppointmentOutcome.InvalidStatus => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidStatus,
            "The appointment can no longer be changed.", "Cancelled, Showed and NoShow appointments cannot be rescheduled or edited."),
        AppointmentOutcome.InvalidTransition => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidTransition,
            "That change is not allowed from the current state."),
        AppointmentOutcome.Stale => IfMatch.Stale(),
        AppointmentOutcome.Forbidden => Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.",
            "Booking over another appointment needs lead.assign at the rooftop."),
        _ => throw new InvalidOperationException($"No answer for {result.Outcome}."),
    };
}
