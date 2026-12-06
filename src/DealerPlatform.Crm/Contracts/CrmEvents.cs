namespace DealerPlatform.Crm.Contracts;

/// <summary>
/// Routing keys and payloads (version 1) of the lead events lead processing writes to the outbox (Plan 3 Task 7). Payloads carry
/// identifiers only: <c>RealtimeNotificationHandler</c> (bindings <c>crm:crm.lead.created</c>, <c>.assigned</c>, <c>.unassigned</c>, <c>.sla_breached</c>) forwards their GUID-valued <c>…Id</c> fields to
/// every browser of the tenant, and no consumer may need personal data from them (the permission-checked API has it). Serialised by
/// the outbox with web (camelCase) JSON.
/// </summary>
public static class CrmEvents
{
    public const string LeadReceived = Contracts.LeadReceived.RoutingKey;
    public const string LeadCreated = "crm.lead.created";
    public const string LeadAssigned = "crm.lead.assigned";
    public const string LeadUnassigned = "crm.lead.unassigned";
    public const string LeadSlaBreached = "crm.lead.sla_breached";
    public const string OpportunityStatusChanged = "crm.opportunity.status_changed";

    /// <summary>The scheduled job (kind) that checks a new lead's first response: refId is the lead id.</summary>
    public const string FirstResponseDueJob = "crm.lead.first_response_due";

    /// <summary>The scheduled job (kind) that re-enqueues a lead still Received after intake: refId is the raw payload id.</summary>
    public const string ReconcileJob = "crm.lead.reconcile";

    /// <summary>
    /// <c>crm.message.queued</c> (Plan 3 Task 11): an outbound <c>crm.Message</c> is <c>Queued</c>; consumer <c>crm-messages</c> sends it.
    /// Payload <see cref="MessageQueuedEvent"/> (the id only). Not bound by the realtime layer.
    /// </summary>
    public const string MessageQueued = "crm.message.queued";

    /// <summary>The scheduled job (kind) that sends a message deferred by quiet hours: refId is the message id (Task 11).</summary>
    public const string MessageSendJob = "crm.message.send";

    /// <summary>
    /// <c>crm.message.received</c> (Task 12): an inbound SMS or email reply was appended to a customer's conversation. Payload
    /// <see cref="MessageReceivedEvent"/>, ids only; the realtime layer binds it and tells the assignee.
    /// </summary>
    public const string MessageReceived = "crm.message.received";

    /// <summary>
    /// <c>crm.revocation.flagged</c> (Task 12, R35): a Tier 3 possible revocation was recorded for staff review. Payload
    /// <see cref="RevocationFlaggedEvent"/>, ids only; bound by the realtime layer.
    /// </summary>
    public const string RevocationFlagged = "crm.revocation.flagged";

    /// <summary>
    /// <c>crm.sms.system_reply</c> (Task 12): send the one-time opt-out confirmation or the HELP reply to a number, whatever its consent
    /// (TCPA allows the confirmation; CTIA requires HELP). Payload <see cref="SystemSmsRequestedEvent"/>, which carries the recipient
    /// number (personal data, like <c>crm.lead.received</c>): consumed only by <c>crm-system-sms</c>, never bound by the realtime layer.
    /// </summary>
    public const string SystemSmsRequested = "crm.sms.system_reply";

    /// <summary>The scheduled job (kind) that turns a still-open possible revocation into an opt-out: refId is the record id (R35).</summary>
    public const string RevocationAutoConvertJob = "crm.revocation.autoconvert";
}

/// <summary><c>crm.message.received</c>: identifiers only. <see cref="AssignedUserId"/> is the newest open lead's salesperson at the rooftop, else the customer's owner.</summary>
public sealed record MessageReceivedEvent(Guid MessageId, Guid CustomerId, Guid RooftopId, Guid? AssignedUserId);

/// <summary><c>crm.revocation.flagged</c>: identifiers only.</summary>
public sealed record RevocationFlaggedEvent(Guid RevocationId, Guid? CustomerId, Guid RooftopId);

/// <summary>The automatic texts a <see cref="SystemSmsRequestedEvent"/> can ask for.</summary>
public static class SystemSmsKinds
{
    /// <summary>The one-time confirmation after a Tier 1 or Tier 2 opt-out that changed the number's state.</summary>
    public const string OptOutConfirmation = "optout-confirmation";

    /// <summary>The canned HELP reply (rooftop name and number).</summary>
    public const string Help = "help";
}

/// <summary>
/// <c>crm.sms.system_reply</c>. <see cref="RequestId"/> is the provider idempotency key; <see cref="To"/> is the recipient (E.164, personal
/// data: never log); the sending rooftop is the envelope's <c>RooftopId</c>. Prints the ids only.
/// </summary>
public sealed record SystemSmsRequestedEvent(Guid RequestId, string Kind, string To, Guid RooftopId)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("RequestId = ").Append(RequestId).Append(", Kind = ").Append(Kind).Append(", RooftopId = ").Append(RooftopId);
        return true;
    }
}

/// <summary><c>crm.message.queued</c>: identifiers only; the consumer reads the message row (body, recipient) itself.</summary>
public sealed record MessageQueuedEvent(Guid MessageId);

/// <summary><c>crm.lead.created</c>: a lead row exists (also for a linked duplicate). Plan 4 links <c>FormSubmission.LeadId</c> from it.</summary>
public sealed record LeadCreatedEvent(Guid LeadId, Guid CustomerId, Guid RooftopId, Guid? FormSubmissionId);

/// <summary><c>crm.lead.assigned</c>: routing picked a salesperson (and possibly a BDC user). The realtime layer tells the assignee.</summary>
public sealed record LeadAssignedEvent(Guid LeadId, Guid CustomerId, Guid RooftopId, Guid AssignedUserId, Guid? BdcUserId);

/// <summary><c>crm.lead.unassigned</c>: no routing rule had an eligible member; the lead waits for a manager.</summary>
public sealed record LeadUnassignedEvent(Guid LeadId, Guid RooftopId);

/// <summary><c>crm.lead.sla_breached</c>: the first-response deadline passed with no response recorded.</summary>
public sealed record LeadSlaBreachedEvent(Guid LeadId, Guid RooftopId, Guid? AssignedUserId);

/// <summary>
/// <c>crm.opportunity.status_changed</c> (Plan 3 Task 9): an opportunity moved stage (including a reopen). Ids plus the two stage
/// names (<c>OpportunityStage</c> as text); the realtime layer forwards only the GUID-valued fields.
/// </summary>
public sealed record OpportunityStatusChangedEvent(Guid OpportunityId, Guid CustomerId, Guid RooftopId, string From, string To, Guid? SalespersonId);
