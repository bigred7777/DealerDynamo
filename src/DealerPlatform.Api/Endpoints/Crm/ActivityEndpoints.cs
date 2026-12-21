using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Activities and the customer timeline (Plan 3 Task 10). Activity bodies are customer data: request and response bodies never
/// reach the logs.
/// <list type="bullet">
/// <item><c>POST /api/activities {kind, direction?, outcome?, durationSeconds?, body?, customerId?, leadId?, opportunityId?, occurredAt?}</c>
/// → 201 <c>{id}</c>. Needs <c>lead.write</c> when linked to a lead or opportunity (the row's rooftop must be in that scope, else 404),
/// otherwise <c>customer.write</c> (403 without it). At least one link is required (400). <c>occurredAt</c> defaults to now and may not be
/// more than 5 minutes in the future (400). <c>TaskCompleted</c> is written by completing a task, never here. An <b>outbound</b>
/// <c>Call</c>, <c>Email</c> or <c>Sms</c> on a lead records the lead's first response at <c>occurredAt</c> in the same transaction (once;
/// it cancels the SLA job). That bumps the lead's <c>RowVersion</c>: a client holding the lead's ETag gets 412 on its next change to the
/// lead and must re-read it. That is expected.</item>
/// <item><c>GET /api/customers/{id}/timeline?before=&amp;take=</c> (<c>customer.read</c>): <c>Activity</c> and <c>Message</c> rows merged, each naming who logged or wrote it (<c>userDisplayName</c>, one people-directory read per page; a message only when a person wrote it),
/// newest first; <c>take</c> 1..100 (default 50). Answer <c>{items, nextBefore}</c> (<c>nextBefore</c> null on the last page).
/// <para><b>Cursor.</b> <c>before</c> is either a bare ISO-8601 timestamp (strictly older rows) or the composite
/// <c>{timestamp}_{id}</c> that <c>nextBefore</c> always is: rows are ordered by (time, id) descending, so two rows at the same instant
/// are never skipped or repeated across pages. Pass <c>nextBefore</c> back unchanged.</para>
/// <para><b>Scope.</b> <c>crm.Activity</c> has no rooftop of its own (Task 3 ruling). A <i>customer-only</i> activity is visible
/// tenant-wide to anyone with <c>customer.read</c>. An activity linked to a lead or opportunity takes that row's rooftop and is omitted
/// unless the caller holds <c>lead.read</c> there (so a caller without <c>lead.read</c> sees none of them); one linked to both must pass
/// for both. A message takes its conversation's rooftop (checked against <c>customer.read</c>); a conversation with no rooftop is
/// tenant-wide. Omitted rows are simply absent; the endpoint never says they exist. An unknown customer is 404.</para></item>
/// </list>
/// </summary>
public static class ActivityEndpoints
{
    public const int DefaultTake = 50;

    public sealed record ActivityRequest(
        string? Kind, string? Direction, string? Outcome, int? DurationSeconds, string? Body, Guid? CustomerId, Guid? LeadId, Guid? OpportunityId,
        DateTime? OccurredAt);

    public sealed record CreatedResponse(Guid Id);

    public sealed record TimelineResponse(IReadOnlyList<TimelineItem> Items, string? NextBefore);

    public static IEndpointRouteBuilder MapActivityEndpoints(this IEndpointRouteBuilder app)
    {
        // The exact permission depends on the links in the body, so the route passes on either and the handler checks the one it needs.
        app.MapPost("/api/activities", CreateAsync).RequireAnyPermission("lead.write", "customer.write")
            .Documented().WithName("logActivity").WithTags(OpenApiSetup.CrmTag).Produces<CreatedResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The customer, lead or opportunity was not found, or is outside your rooftops (problem type not-found).");
        app.MapGet("/api/customers/{id:guid}/timeline", TimelineAsync).RequirePermission("customer.read")
            .Documented().WithName("getCustomerTimeline").WithTags(OpenApiSetup.CrmTag).Produces<TimelineResponse>();
        return app;
    }

    private static async Task<IResult> CreateAsync(ActivityRequest body, HttpResponse response, ActivityService activities, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var kind = PipelineHttp.ParseEnum<ActivityKind>(body.Kind);
        if (kind is null || kind == ActivityKind.TaskCompleted)
            errors["kind"] = "Must be Call, Email, Sms, Note or Visit.";
        Direction? direction = null;
        if (body.Direction is not null && (direction = PipelineHttp.ParseEnum<Direction>(body.Direction)) is null)
            errors["direction"] = "Must be Inbound or Outbound.";
        if (body.CustomerId is null && body.LeadId is null && body.OpportunityId is null)
            errors["customerId"] = "Link the activity to a customer, lead or opportunity.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var leadWrite = scope.AllowedRooftops("lead.write");
        var linked = body.LeadId is not null || body.OpportunityId is not null;
        if (linked ? leadWrite.Count == 0 : scope.AllowedRooftops("customer.write").Count == 0)
            return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.");

        var input = new ActivityInput(kind!.Value, direction, body.Outcome, body.DurationSeconds, body.Body, body.CustomerId, body.LeadId, body.OpportunityId,
            body.OccurredAt is { } at ? Utc(at) : null);
        var result = await activities.CreateAsync(input, leadWrite, ct);
        return result.Outcome == PipelineOutcome.Ok
            ? TypedResults.Created($"/api/customers/{body.CustomerId}/timeline", new CreatedResponse(result.Id!.Value))
            : PipelineHttp.Answer(result, response, "The customer, lead or opportunity was not found.");
    }

    private static async Task<IResult> TimelineAsync(
        Guid id, string? before, int? take, ActivityService activities, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var size = take ?? DefaultTake;
        if (size is < 1 or > ActivityService.MaxTake)
            errors["take"] = $"Must be between 1 and {ActivityService.MaxTake}.";
        TimelineCursor? cursor = null;
        if (before is not null)
        {
            if (TimelineCursor.TryParse(before, out var parsed))
                cursor = parsed;
            else
                errors["before"] = "Must be an ISO-8601 timestamp, or a nextBefore cursor from a previous page.";
        }

        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var page = await activities.TimelineAsync(id, cursor, size, scope.AllowedRooftops("lead.read"), scope.AllowedRooftops("customer.read"), ct);
        return page is null
            ? PipelineHttp.NotFound("The customer was not found.")
            : TypedResults.Ok(new TimelineResponse(page.Items, page.NextBefore));
    }

    internal static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
