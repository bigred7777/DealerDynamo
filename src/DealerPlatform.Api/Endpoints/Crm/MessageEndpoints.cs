using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Outbound messages (Plan 3 Task 11). Bodies, subjects and contact points are customer data: they never reach the logs.
/// <list type="bullet">
/// <item><c>POST /api/customers/{id}/messages {channel, contactPoint, rooftopId, templateId? | body, subject?, leadId?}</c> (<c>lead.write</c>): a
/// staff (<c>Conversational</c>) send. <c>channel</c> is <c>Sms</c> or <c>Email</c>; <c>contactPoint</c> must be one of the customer's
/// numbers or addresses (normalised first); exactly one of <c>templateId</c> (same channel, tenant-wide or at <c>rooftopId</c>) and
/// <c>body</c> (which may use the same merge fields; unknown fields are 400); an SMS is at most 1600 characters once rendered, and has no
/// subject. <c>leadId</c> (optional) names the lead the message answers: it must be that customer's lead at <c>rooftopId</c> (400
/// otherwise), and the send then records that lead's first response only. 404 when the rooftop is outside the caller's <c>lead.write</c> scope or the customer does not exist. 409
/// <c>no-sender-address</c> when the rooftop has no <c>crm</c> inbound address for the channel; 409 <c>quiet-hours</c> with
/// <c>notBefore</c> (UTC) when it is outside the window in any candidate zone; 409 with the consent reason (<c>sms-no-optin</c>,
/// <c>sms-requires-written-consent</c>, <c>email-opted-out</c>, <c>quiet-hours-no-common-window</c>) as the type slug and
/// <c>reason</c>. Otherwise 202 <c>{messageId, conversationId}</c>: the message is <c>Queued</c> and <c>crm.message.queued</c> is in the
/// outbox; the <c>crm-messages</c> worker re-checks consent and sends it.</item>
/// </list>
/// </summary>
public static class MessageEndpoints
{
    public sealed record SendRequest(string? Channel, string? ContactPoint, Guid? RooftopId, Guid? TemplateId, string? Body, string? Subject, Guid? LeadId);

    public sealed record QueuedResponse(Guid MessageId, Guid ConversationId);

    public static IEndpointRouteBuilder MapMessageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/customers/{id:guid}/messages", SendAsync).RequirePermission("lead.write")
            .Documented().WithName("sendCustomerMessage").WithTags(OpenApiSetup.CrmTag).Produces<QueuedResponse>(StatusCodes.Status202Accepted)
            .WithProblem(StatusCodes.Status409Conflict,
                "Not queued: the rooftop has no sender address for the channel (problem type no-sender-address); a text outside the allowed hours "
                + "(problem type quiet-hours, with notBefore: the earliest time it may be sent, UTC); or the recipient's consent refuses it (the type's "
                + "slug is the consent reason, also in reason: sms-no-optin, sms-requires-written-consent, email-opted-out, quiet-hours-no-common-window).")
            .WithProblem(StatusCodes.Status503ServiceUnavailable,
                "The key that protects people's names cannot be reached right now (a salesperson field in the message needs the sender's name); "
                + "try again shortly (problem type service-unavailable).");
        return app;
    }

    private static async Task<IResult> SendAsync(
        Guid id, SendRequest body, PlatformDbContext db, MessageService messages, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var channel = PipelineHttp.ParseEnum<ContactChannel>(body.Channel);
        if (channel is not (ContactChannel.Sms or ContactChannel.Email))
            errors["channel"] = "Must be Sms or Email.";
        if (body.RooftopId is null)
            errors["rooftopId"] = "Required.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var input = new SendMessageInput(id, body.RooftopId!.Value, channel!.Value, body.ContactPoint, body.TemplateId, body.Body, body.Subject, body.LeadId);
        var result = await messages.QueueAsync(db, input, MessagePurpose.Conversational, scope.AllowedRooftops("lead.write"), ct);
        return result.Outcome switch
        {
            QueueOutcome.Queued => TypedResults.Accepted((string?)null, new QueuedResponse(result.MessageId!.Value, result.ConversationId!.Value)),
            QueueOutcome.Invalid => PipelineHttp.Invalid(new Dictionary<string, string>(result.Errors!, StringComparer.Ordinal)),
            QueueOutcome.NotFound => PipelineHttp.NotFound("The customer or rooftop was not found."),
            QueueOutcome.NoSenderAddress => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.NoSenderAddress,
                "The rooftop has no sender address for this channel.", "Ask an operator to assign a crm inbound address for the channel to this rooftop."),
            QueueOutcome.Deferred => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.QuietHours,
                "It is outside the allowed sending hours for this recipient.", "Try again at or after notBefore.",
                new Dictionary<string, object?> { ["notBefore"] = DateTime.SpecifyKind(result.NotBeforeUtc!.Value, DateTimeKind.Utc) }),
            QueueOutcome.Denied => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ForSlug(result.Reason!),
                "The recipient's consent does not allow this message.", null, new Dictionary<string, object?> { ["reason"] = result.Reason }),
            _ => throw new InvalidOperationException("Unexpected queue outcome."),
        };
    }
}
