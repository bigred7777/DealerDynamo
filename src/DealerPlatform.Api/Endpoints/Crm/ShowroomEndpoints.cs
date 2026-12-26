using System.Globalization;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Showroom;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/showroom</c> (Plan 3 Task 14): the salesperson up queue and the walk-in log. Rooftop-owned: a rooftop (or a visit's rooftop)
/// outside the caller's rooftops for the route's permission is 404. Request and response bodies never reach the logs (PII).
/// <list type="bullet">
/// <item><c>GET /api/showroom/{rooftopId}/up-queue</c> (<c>lead.read</c>) → <c>[{userId, displayName, position, status,
/// canTakeCustomers}]</c>; <c>canTakeCustomers</c>: active and holding <c>lead.write</c> there, the rule a walk-in uses.</item>
/// <item><c>POST …/up-queue/join|leave|away|back</c> (<c>lead.write</c> at the rooftop) act on the caller; <c>POST …/up-queue/reorder
/// {userIds}</c> (<c>lead.assign</c>) must list exactly the current members (400 otherwise). Each answers 200 with the queue; 409 for a
/// join by a member or a leave/away/back by a non-member. <c>DELETE …/up-queue/{userId}</c> (<c>lead.assign</c>): a manager removes a
/// member (404 for a non-member). <c>POST …/up-queue/move {userId, direction: "up" | "down", passingUserId}</c> (<c>lead.assign</c>) moves
/// a member past <c>passingUserId</c>, the neighbour the screen showed in that direction: 200 with the queue; 409 <c>conflict</c> with nothing
/// changed when that person is not the neighbour there now; 404 for a non-member <c>userId</c>.</item>
/// <item><c>POST /api/showroom/visits {rooftopId, customerId?|newCustomer{firstName,lastName,phone?,email?}, upType, salespersonId?,
/// opportunityId?, clientKey?}</c> (<c>lead.write</c>) → 201 <c>{visitId, customerId, opportunityId, salespersonId, customerCreated, replayed,
/// endedEarlierVisitId}</c> (<c>customerCreated</c> false when an existing customer was used; <c>replayed</c> true when <c>clientKey</c> was sent
/// before and this is the visit it logged then); 409 <c>no-salesperson-available</c>, <c>customer-already-in-showroom</c> (with <c>visitId</c>,
/// <c>arrivedAt</c>, <c>salespersonId</c>), or <c>conflict</c> for a key of another store's, another customer's or a deleted visit. See <see cref="ShowroomService.StartVisitAsync"/>.</item>
/// <item><c>POST /api/showroom/visits/{id}/depart {outcome}</c> (<c>lead.write</c>) → 200; 409 <c>visit-already-ended</c>.</item>
/// <item><c>POST /api/showroom/visits/{id}/call</c> (<c>lead.write</c>) → 200 <c>{called}</c>: asks the visit's salesperson to come back;
/// <c>called</c> false when nothing was sent (called for less than a minute ago, no salesperson, or the caller is the salesperson); 409
/// <c>visit-already-ended</c>. See <see cref="ShowroomService.CallSalespersonAsync"/>.</item>
/// <item><c>POST /api/showroom/visits/{id}/handover {to: "next" | "me", expectedSalespersonId}</c> (<c>lead.write</c>) → 200
/// <c>{salespersonId}</c>; 400 on <c>to</c> for a caller who cannot take customers there; 409 <c>no-salesperson-available</c>, or
/// <c>conflict</c> when the visit ended or has another salesperson than the one expected. See <see cref="ShowroomService.HandOverAsync"/>.</item>
/// <item><c>GET /api/showroom/{rooftopId}/board?date=yyyy-MM-dd</c> (<c>lead.read</c>): that rooftop-local day's visits (default today
/// there), newest first; dates outside 1900-01-01..9998-12-31 are 400; 409 <c>no-time-zone</c> when the rooftop has no known time zone.</item>
/// <item><c>GET /api/showroom/{rooftopId}/open-visits</c> (<c>lead.read</c>) → <c>{visits, more}</c>: every visit there that has not ended,
/// whatever day it arrived, oldest first, with the board's row shape; at most the <see cref="ShowroomService.MaxOpenVisits"/> newest,
/// <c>more</c> true when older ones were left out. Needs no time zone.</item>
/// </list>
/// The path segment is bound as <c>{rooftop}</c>, not <c>{rooftopId}</c>, on purpose: <c>RequirePermission</c> answers 403 for a route
/// value named <c>rooftopId</c> outside the caller's roles, while the CRM rule is 404 for a rooftop outside scope. So the filter checks
/// "the permission at any rooftop" and every handler checks the exact rooftop with <see cref="IRooftopScope"/>.
/// </summary>
public static class ShowroomEndpoints
{
    private const int NameMaxLength = 100;

    public sealed record NewCustomerRequest(string? FirstName, string? LastName, string? Phone, string? Email);

    public sealed record StartVisitRequest(
        Guid? RooftopId, Guid? CustomerId, NewCustomerRequest? NewCustomer, string? UpType, Guid? SalespersonId, Guid? OpportunityId,
        Guid? ClientKey);

    public sealed record StartVisitResponse(
        Guid VisitId, Guid CustomerId, Guid OpportunityId, Guid SalespersonId, bool CustomerCreated, bool Replayed, Guid? EndedEarlierVisitId);

    public sealed record DepartRequest(string? Outcome);

    public sealed record DepartResponse(Guid VisitId);

    public sealed record CallResponse(bool Called);

    public sealed record HandOverRequest(string? To, Guid? ExpectedSalespersonId);

    public sealed record HandOverResponse(Guid SalespersonId);

    public sealed record ReorderRequest(IReadOnlyList<Guid>? UserIds);

    public sealed record MoveRequest(Guid? UserId, string? Direction, Guid? PassingUserId);

    public static IEndpointRouteBuilder MapShowroomEndpoints(this IEndpointRouteBuilder app)
    {
        // CRM showroom Task 3: documented for the screens. Every answer that names people is 503 while the key that protects the names is away.
        const string namesUnavailable =
            "The key that protects people's names cannot be reached right now; try again shortly (problem type service-unavailable).";
        const string notInQueue = "You are not in the up queue (problem type conflict).";
        const string noSuchMember = "The rooftop is outside your lead.assign rooftops, or the person is not a member of its up queue (problem type not-found).";
        var showroom = app.MapGroup("/api/showroom");
        showroom.MapGet("/{rooftop:guid}/up-queue", QueueAsync).RequirePermission("lead.read")
            .Documented().WithName("getUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/join", (Guid rooftop, UpQueueService q, PlatformDbContext db, IRooftopScope s, CancellationToken ct) =>
            SelfAsync(rooftop, q, db, s, (user, token) => q.JoinAsync(rooftop, user, token), ct)).RequirePermission("lead.write")
            .Documented().WithName("joinUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status409Conflict, "You are already in the up queue (problem type conflict).")
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/leave", (Guid rooftop, UpQueueService q, PlatformDbContext db, IRooftopScope s, CancellationToken ct) =>
            SelfAsync(rooftop, q, db, s, (user, token) => q.LeaveAsync(rooftop, user, token), ct)).RequirePermission("lead.write")
            .Documented().WithName("leaveUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status409Conflict, notInQueue)
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/away", (Guid rooftop, UpQueueService q, PlatformDbContext db, IRooftopScope s, CancellationToken ct) =>
            SelfAsync(rooftop, q, db, s, (user, token) => q.AwayAsync(rooftop, user, token), ct)).RequirePermission("lead.write")
            .Documented().WithName("stepAwayFromUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status409Conflict, notInQueue)
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/back", (Guid rooftop, UpQueueService q, PlatformDbContext db, IRooftopScope s, CancellationToken ct) =>
            SelfAsync(rooftop, q, db, s, (user, token) => q.BackAsync(rooftop, user, token), ct)).RequirePermission("lead.write")
            .Documented().WithName("returnToUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status409Conflict, notInQueue)
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/reorder", ReorderAsync).RequirePermission("lead.assign")
            .Documented().WithName("reorderUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/{rooftop:guid}/up-queue/move", MoveAsync).RequirePermission("lead.assign")
            .Documented().WithName("moveInUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status404NotFound, noSuchMember)
            .WithProblem(StatusCodes.Status409Conflict,
                "The queue changed: passingUserId is not the member's neighbour in that direction now, and nothing changed (problem type conflict).")
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapDelete("/{rooftop:guid}/up-queue/{userId:guid}", RemoveAsync).RequirePermission("lead.assign")
            .Documented().WithName("removeFromUpQueue").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<UpQueueEntry>>()
            .WithProblem(StatusCodes.Status404NotFound, noSuchMember)
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapPost("/visits", StartAsync).RequirePermission("lead.write")
            .Documented().WithName("startShowroomVisit").WithTags(OpenApiSetup.CrmTag).Produces<StartVisitResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your lead.write rooftops (problem type not-found).")
            .WithProblem(StatusCodes.Status409Conflict,
                "No salesperson was named and nobody in the up queue is available and able to take customers (problem type no-salesperson-available); or "
                + "the customer has an open visit at the store from today, or from any day when the store has no time zone (problem type "
                + "customer-already-in-showroom, with that visit's visitId, arrivedAt and salespersonId); or clientKey belongs to another store's or "
                + "another customer's visit, or to a deleted one (problem type conflict). "
                + "Nothing was logged.");
        showroom.MapPost("/visits/{id:guid}/depart", DepartAsync).RequirePermission("lead.write")
            .Documented().WithName("endShowroomVisit").WithTags(OpenApiSetup.CrmTag).Produces<DepartResponse>()
            .WithProblem(StatusCodes.Status409Conflict, "The visit has already ended (problem type visit-already-ended).");
        showroom.MapPost("/visits/{id:guid}/call", CallAsync).RequirePermission("lead.write")
            .Documented().WithName("callShowroomVisitSalesperson").WithTags(OpenApiSetup.CrmTag).Produces<CallResponse>()
            .WithProblem(StatusCodes.Status409Conflict, "The visit has already ended (problem type visit-already-ended). Nothing was sent.");
        showroom.MapPost("/visits/{id:guid}/handover", HandOverAsync).RequirePermission("lead.write")
            .Documented().WithName("handOverShowroomVisit").WithTags(OpenApiSetup.CrmTag).Produces<HandOverResponse>()
            .WithProblem(StatusCodes.Status400BadRequest,
                "The request is not valid (problem type validation-failed, field messages in errors): to is neither next nor me; or it is me and the caller "
                + "cannot take customers at the store any more (errors.to: You cannot take customers at this store.). Or the antiforgery token is missing or invalid.")
            .WithProblem(StatusCodes.Status409Conflict,
                "Nobody else in the up queue is available and able to take customers (problem type no-salesperson-available); or the visit has ended, or "
                + "its salesperson is not expectedSalespersonId (problem type conflict). Nothing changed.");
        showroom.MapGet("/{rooftop:guid}/board", BoardAsync).RequirePermission("lead.read")
            .Documented().WithName("getShowroomBoard").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<BoardVisit>>()
            .WithProblem(StatusCodes.Status409Conflict, "The store has no time zone, or not a known one, so its day cannot be worked out (problem type no-time-zone).")
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        showroom.MapGet("/{rooftop:guid}/open-visits", OpenVisitsAsync).RequirePermission("lead.read")
            .Documented().WithName("getOpenShowroomVisits").WithTags(OpenApiSetup.CrmTag).Produces<OpenVisits>()
            .WithProblem(StatusCodes.Status503ServiceUnavailable, namesUnavailable);
        return app;
    }

    private static async Task<IResult> QueueAsync(Guid rooftop, UpQueueService queue, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.read").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        return TypedResults.Ok(await queue.ListAsync(rooftop, ct));
    }

    /// <summary>A change the caller makes to their own queue row, at a rooftop where they hold <c>lead.write</c>.</summary>
    private static async Task<IResult> SelfAsync(
        Guid rooftopId, UpQueueService queue, PlatformDbContext db, IRooftopScope scope, Func<Guid, CancellationToken, Task<ShowroomResult>> change,
        CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.write").Contains(rooftopId) || db.Tenant.UserId is not { } userId)
            return PipelineHttp.NotFound("The rooftop was not found.");
        return await AnswerQueueAsync(await change(userId, ct), queue, rooftopId, ct);
    }

    private static async Task<IResult> ReorderAsync(Guid rooftop, ReorderRequest body, UpQueueService queue, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.assign").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        if (body.UserIds is not { } userIds)
            return PipelineHttp.Invalid(new() { ["userIds"] = "Required." });
        return await AnswerQueueAsync(await queue.ReorderAsync(rooftop, userIds, ct), queue, rooftop, ct);
    }

    /// <summary>
    /// A manager moves a member one place, past the named neighbour; a non-member is 404, someone who is not the neighbour now is 409. The
    /// direction is exactly <c>up</c> or <c>down</c>.
    /// </summary>
    private static async Task<IResult> MoveAsync(Guid rooftop, MoveRequest body, UpQueueService queue, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.assign").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.UserId is null)
            errors["userId"] = "Required.";
        MoveDirection? direction = body.Direction switch
        {
            "up" => MoveDirection.Up,
            "down" => MoveDirection.Down,
            _ => null,
        };
        if (direction is null)
            errors["direction"] = "Must be up or down.";
        if (body.PassingUserId is null)
            errors["passingUserId"] = "Required.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        return await AnswerMemberAsync(await queue.MoveAsync(rooftop, body.UserId!.Value, direction!.Value, body.PassingUserId!.Value, ct), queue, rooftop, ct);
    }

    /// <summary>A manager removes a member (for example one disabled or no longer holding lead.write); a non-member is 404.</summary>
    private static async Task<IResult> RemoveAsync(Guid rooftop, Guid userId, UpQueueService queue, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.assign").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        return await AnswerMemberAsync(await queue.RemoveAsync(rooftop, userId, ct), queue, rooftop, ct);
    }

    /// <summary>The answer to a manager's change of someone else's row: a non-member is 404 (409 is for the caller's own row).</summary>
    private static async Task<IResult> AnswerMemberAsync(ShowroomResult result, UpQueueService queue, Guid rooftopId, CancellationToken ct) =>
        result.Outcome == ShowroomOutcome.NotInQueue
            ? PipelineHttp.NotFound("No such member of the up queue.")
            : await AnswerQueueAsync(result, queue, rooftopId, ct);

    private static async Task<IResult> AnswerQueueAsync(ShowroomResult result, UpQueueService queue, Guid rooftopId, CancellationToken ct) =>
        result.Outcome == ShowroomOutcome.Ok ? TypedResults.Ok(await queue.ListAsync(rooftopId, ct)) : Problem(result);

    private static async Task<IResult> StartAsync(StartVisitRequest body, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.RooftopId is not { } rooftopId)
            return PipelineHttp.Invalid(new() { ["rooftopId"] = "Required." });
        if (!scope.AllowedRooftops("lead.write").Contains(rooftopId))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var upType = PipelineHttp.ParseEnum<UpType>(body.UpType);
        if (upType is null)
            errors["upType"] = $"Must be one of {string.Join(", ", Enum.GetNames<UpType>())}.";
        NewCustomer? newCustomer = null;
        if (body.CustomerId is null == body.NewCustomer is null)
            errors["customerId"] = "Give either customerId or newCustomer.";
        else if (body.NewCustomer is { } person)
            newCustomer = NewCustomerFrom(person, rooftopId, errors);
        if (body.NewCustomer is not null && body.OpportunityId is not null)
            errors["opportunityId"] = "A new customer has no opportunity yet.";
        if (body.ClientKey == Guid.Empty)
            errors["clientKey"] = "Must not be all zeros."; // what a client that forgot to make one sends: they would all share it
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var result = await showroom.StartVisitAsync(
            new StartVisit(rooftopId, body.CustomerId, newCustomer, upType!.Value, body.SalespersonId, body.OpportunityId, body.ClientKey), ct);
        if (result.Outcome != ShowroomOutcome.Ok)
            return Problem(result);
        var v = result.Visit!;
        return TypedResults.Created((string?)null, new StartVisitResponse(
            v.VisitId, v.CustomerId, v.OpportunityId, v.SalespersonId, v.CustomerCreated, v.Replayed, v.EndedEarlierVisitId));
    }

    private static NewCustomer? NewCustomerFrom(NewCustomerRequest p, Guid rooftopId, Dictionary<string, string> errors)
    {
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? null : p.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? null : p.LastName.Trim();
        if (first is null && last is null)
            errors["newCustomer.lastName"] = "A first or last name is required.";
        if (first?.Length > NameMaxLength)
            errors["newCustomer.firstName"] = $"At most {NameMaxLength} characters.";
        if (last?.Length > NameMaxLength)
            errors["newCustomer.lastName"] = $"At most {NameMaxLength} characters.";
        string? phone = null, email = null;
        if (!string.IsNullOrWhiteSpace(p.Phone) && (phone = ContactPoints.NormalizePhone(p.Phone)) is null)
            errors["newCustomer.phone"] = "Not a valid phone number.";
        if (!string.IsNullOrWhiteSpace(p.Email) && (email = ContactPoints.NormalizeEmail(p.Email)) is null)
            errors["newCustomer.email"] = "Not a valid email address.";
        return new NewCustomer(CustomerType.Individual, first, last, null, rooftopId,
            email is null ? [] : [new NewEmail(email, ContactLabel.Other, IsPrimary: true)],
            phone is null ? [] : [new NewPhone(phone, ContactLabel.Mobile, IsPrimary: true)],
            ShowroomService.CustomerSource);
    }

    private static async Task<IResult> DepartAsync(Guid id, DepartRequest body, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        var outcome = body.Outcome?.Trim();
        if (string.IsNullOrEmpty(outcome) || outcome.Length > ShowroomService.MaxOutcomeLength)
            return PipelineHttp.Invalid(new() { ["outcome"] = $"Required, at most {ShowroomService.MaxOutcomeLength} characters." });
        var result = await showroom.DepartAsync(id, outcome, scope.AllowedRooftops("lead.write"), ct);
        return result.Outcome == ShowroomOutcome.Ok ? TypedResults.Ok(new DepartResponse(id)) : Problem(result);
    }

    private static async Task<IResult> CallAsync(Guid id, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        var result = await showroom.CallSalespersonAsync(id, scope.AllowedRooftops("lead.write"), ct);
        return result.Outcome == ShowroomOutcome.Ok ? TypedResults.Ok(new CallResponse(result.Called)) : Problem(result);
    }

    private static async Task<IResult> HandOverAsync(
        Guid id, HandOverRequest body, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        HandOverTo? to = body.To switch
        {
            "next" => HandOverTo.Next,
            "me" => HandOverTo.Me,
            _ => null,
        };
        if (to is not { } taker)
            return PipelineHttp.Invalid(new() { ["to"] = "Must be next or me." });
        var result = await showroom.HandOverAsync(id, taker, body.ExpectedSalespersonId, scope.AllowedRooftops("lead.write"), ct);
        return result.Outcome == ShowroomOutcome.Ok ? TypedResults.Ok(new HandOverResponse(result.SalespersonId!.Value)) : Problem(result);
    }

    private static async Task<IResult> BoardAsync(Guid rooftop, string? date, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.read").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        DateOnly? day = null;
        if (date is not null)
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                || parsed < ShowroomService.MinBoardDate || parsed > ShowroomService.MaxBoardDate)
                return PipelineHttp.Invalid(new()
                {
                    ["date"] = $"Must be a date (yyyy-MM-dd) from {ShowroomService.MinBoardDate:yyyy-MM-dd} to {ShowroomService.MaxBoardDate:yyyy-MM-dd}.",
                });
            day = parsed;
        }

        return await showroom.BoardAsync(rooftop, day, ct) is { } visits
            ? TypedResults.Ok(visits)
            : Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.NoTimeZone, "The store has no time zone.",
                "The store's time zone is not set or is not a known one, so its day cannot be worked out.");
    }

    private static async Task<IResult> OpenVisitsAsync(Guid rooftop, ShowroomService showroom, IRooftopScope scope, CancellationToken ct)
    {
        if (!scope.AllowedRooftops("lead.read").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");
        return TypedResults.Ok(await showroom.OpenVisitsAsync(rooftop, ct));
    }

    private static IResult Problem(ShowroomResult result) => result.Outcome switch
    {
        ShowroomOutcome.NotFound => PipelineHttp.NotFound("The visit was not found."),
        ShowroomOutcome.Invalid => PipelineHttp.Invalid(result.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal)),
        ShowroomOutcome.NoSalespersonAvailable => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.NoSalespersonAvailable,
            "No salesperson is available.", "Nobody in the up queue is available and able to take customers."),
        ShowroomOutcome.VisitAlreadyEnded => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.VisitAlreadyEnded, "The visit has already ended."),
        ShowroomOutcome.AlreadyInQueue => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "You are already in the up queue."),
        ShowroomOutcome.NotInQueue => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "You are not in the up queue."),
        ShowroomOutcome.QueueChanged => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The queue changed."),
        ShowroomOutcome.CustomerAlreadyHere => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.CustomerAlreadyInShowroom,
            "The customer is in the showroom already.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["visitId"] = result.OpenVisit!.VisitId,
                ["arrivedAt"] = result.OpenVisit.ArrivedAt,
                ["salespersonId"] = result.OpenVisit.SalespersonId,
            }),
        ShowroomOutcome.Conflict => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict,
            "This walk-in's key belongs to another visit."),
        ShowroomOutcome.VisitChanged => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The visit changed.",
            "It has ended, or it has another salesperson now."),
        _ => throw new InvalidOperationException($"No answer for {result.Outcome}."),
    };
}
