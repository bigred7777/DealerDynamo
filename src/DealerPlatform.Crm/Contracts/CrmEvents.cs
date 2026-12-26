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
    /// The scheduled job (kind) that releases a tenant's <c>Held</c> raw leads (Plan 5 Task 4): refId is the tenant id. Scheduled by
    /// <c>POST /ops/tenants/{id}/status</c> after a change to Trial or Active; each run releases one batch in arrival order and
    /// reschedules itself while held leads remain.
    /// </summary>
    public const string ReleaseHeldLeadsJob = "crm.lead.release_held";

    /// <summary>
    /// <c>crm.message.queued</c> (Plan 3 Task 11): an outbound <c>crm.Message</c> is <c>Queued</c>; consumer <c>crm-messages</c> sends it.
    /// Payload <see cref="MessageQueuedEvent"/> (the id only). Not bound by the realtime layer.
    /// </summary>
    public const string MessageQueued = "crm.message.queued";

    /// <summary>The scheduled job (kind) that sends a message deferred by quiet hours: refId is the message id (Task 11).</summary>
    public const string MessageSendJob = "crm.message.send";

    /// <summary>
    /// The scheduled job (kind) of the send reaper (Plan 4 Task 2, spec 7.1): refId is the id of a send claimed as Sending, either a
    /// <c>crm.Message</c> or a <c>crm.SystemSmsRequest</c> (the handler tells them apart by which table holds the id). Scheduled by the claim
    /// for its lease end; reschedules itself every minute while it waits within the grace.
    /// </summary>
    public const string MessageReapJob = "crm.message.reap";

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
    /// (TCPA allows the confirmation; CTIA requires HELP). Payload <see cref="SystemSmsRequestedEvent"/>, ids only (fix round 1, R36 M2):
    /// the consumer <c>crm-system-sms</c> reads the number from the OptOut <c>ContactConsent</c> row or the <c>crm.SystemSmsRequest</c> row.
    /// Not bound by the realtime layer.
    /// </summary>
    public const string SystemSmsRequested = "crm.sms.system_reply";

    /// <summary>
    /// <c>crm.revocation.escalated</c> (fix round 1, U6): a word, wrong-number or who-is-this flag reached its two-business-day mark
    /// unresolved; it stays Open (automated and marketing sends stay paused) and managers are told. Payload <see cref="RevocationEscalatedEvent"/>,
    /// ids only; bound by the realtime layer.
    /// </summary>
    public const string RevocationEscalated = "crm.revocation.escalated";

    /// <summary>
    /// The scheduled job (kind) due two business days after a possible revocation (refId = record id, R35): a phrase flag still Open is
    /// turned into an opt-out, any other flag is escalated (U6).
    /// </summary>
    public const string RevocationAutoConvertJob = "crm.revocation.autoconvert";

    /// <summary>
    /// The scheduled job (kind) that runs a sales-process enrollment's current automated step (Plan 3 Task 13): refId is the
    /// <c>crm.ProcessEnrollment</c> id. One job per enrollment; it is rescheduled for each later auto step.
    /// </summary>
    public const string ProcessStepJob = "crm.process.step";

    /// <summary><c>crm.appointment.scheduled</c> (Plan 3 Task 15): an appointment was created. Payload <see cref="AppointmentEvent"/>, ids only.</summary>
    public const string AppointmentScheduled = "crm.appointment.scheduled";

    /// <summary>
    /// <c>crm.appointment.changed</c> (Task 15): an appointment was rescheduled or edited (PATCH) or changed status. Payload
    /// <see cref="AppointmentEvent"/>, ids only.
    /// </summary>
    public const string AppointmentChanged = "crm.appointment.changed";

    /// <summary>
    /// The scheduled job (kind) that sends an appointment's reminder (Task 15): refId is the <c>crm.Appointment</c> id, due at
    /// <c>Appointment.ReminderDueAt</c>.
    /// </summary>
    public const string AppointmentReminderJob = "crm.appointment.reminder";

    /// <summary>
    /// The scheduled job (kind) that sends a campaign (Plan 3 Task 16): refId is the <c>crm.Campaign</c> id, first due at
    /// <c>Campaign.ScheduledAt</c>; each run sends one batch and reschedules itself until every recipient is done.
    /// </summary>
    public const string CampaignSendJob = "crm.campaign.send";

    /// <summary>
    /// <c>crm.usage.threshold</c> (Plan 4 Task 7, spec 7.6): a rooftop's sent units for a channel reached 80% or 100% of its allowance in
    /// the current period; once per threshold per period, and again only after an allowance raise put usage back below it (user
    /// decision 2). Payload <see cref="UsageThresholdEvent"/>: the rooftop id, the channel and
    /// the threshold, nothing else. Bound by the realtime layer.
    /// </summary>
    public const string UsageThreshold = "crm.usage.threshold";

    /// <summary>
    /// The scheduled job (kind) of the third-party consent kill switch (Plan 4 Task 8, spec 7.9 safeguard 5): refId is the tenant id. First
    /// scheduled when an operator grants <c>sms.allowThirdPartyLeadConsent</c>; runs daily while the tenant has a current or future period of
    /// it, and stops (no next run) once none is left.
    /// </summary>
    public const string ThirdPartyConsentCheckJob = "crm.consent.third_party_check";

    /// <summary>
    /// The scheduled job (kind) of the messaging onboarding reconciler (Plan 4 Task 12, spec 7.7): refId is the tenant id. Scheduled when a
    /// provisioning step starts waiting on the provider; runs every 15 minutes while any step of the tenant is WaitingOnProvider, then stops.
    /// </summary>
    public const string OnboardingReconcileJob = "crm.onboarding.reconcile";

    /// <summary>
    /// <c>crm.consent.third_party_disabled</c> (Plan 4 Task 8): the kill switch ended the tenant's third-party consent override. Payload
    /// <see cref="ThirdPartyConsentDisabledEvent"/>: ids only. Bound by the realtime layer.
    /// </summary>
    public const string ThirdPartyConsentDisabled = "crm.consent.third_party_disabled";

    /// <summary>
    /// <c>crm.email.suppression_sync</c> (Plan 4 Task 11, spec 7.4): a Written email opt-in was recorded, so the provider's unsubscribe and
    /// bounce suppressions for the address are cleared (never spam reports). Written to the outbox with the consent row, so it runs after
    /// commit and a provider failure never rolls the consent back. Payload <see cref="EmailSuppressionSyncEvent"/>: the consent id only (the
    /// consumer <c>crm-email-suppression</c> reads the address from the row). Not bound by the realtime layer.
    /// </summary>
    public const string EmailSuppressionSync = "crm.email.suppression_sync";

    /// <summary>
    /// <c>crm.email.bounce_clear</c> (user decision 5, review fix round 1 I2): staff cleared an address's undeliverable flag, so the provider's
    /// <b>bounce</b> suppression for it is lifted (never the unsubscribe or spam report lists: those are the customer's own choice). Written to
    /// the outbox with the clear, so it runs after commit. Payload <see cref="EmailBounceClearEvent"/>: the email contact point id only (the
    /// consumer <c>crm-email-bounce-clear</c> reads the address from the row). Not bound by the realtime layer.
    /// </summary>
    public const string EmailBounceClear = "crm.email.bounce_clear";
}

/// <summary><c>crm.email.bounce_clear</c>: the <c>crm.CustomerEmail</c> row staff cleared; identifiers only.</summary>
public sealed record EmailBounceClearEvent(Guid CustomerEmailId);

/// <summary><c>crm.email.suppression_sync</c>: the Written email OptIn <c>ContactConsent</c> row; identifiers only.</summary>
public sealed record EmailSuppressionSyncEvent(Guid ConsentId);

/// <summary>
/// <c>crm.consent.third_party_disabled</c>: <see cref="EntitlementId"/> is the <c>platform.TenantEntitlement</c> row that was in effect (the
/// first one ended when none was); operators find the rates on its <c>ThirdPartyConsent:KillSwitch</c> audit row. No personal data.
/// </summary>
public sealed record ThirdPartyConsentDisabledEvent(Guid EntitlementId);

/// <summary>
/// <c>crm.usage.threshold</c>: <see cref="RooftopId"/> (null for tenant-level usage), <see cref="Channel"/> (<c>Sms</c> or <c>Email</c>) and
/// <see cref="Threshold"/> (80 or 100, percent of the allowance). No personal data.
/// </summary>
public sealed record UsageThresholdEvent(Guid? RooftopId, string Channel, int Threshold);

/// <summary><c>crm.appointment.scheduled</c> / <c>crm.appointment.changed</c>: identifiers only (<see cref="UserId"/> is the assigned user, if any).</summary>
public sealed record AppointmentEvent(Guid AppointmentId, Guid RooftopId, Guid? UserId);

/// <summary>
/// <c>crm.message.received</c>: identifiers only. <see cref="AssignedUserId"/> is whose reply it is (<c>ReplyWaiting.OwnerAsync</c>): the
/// assignee of the newest open lead at the rooftop (null when that lead has none); with no open lead there, the person who last wrote to the
/// customer from the rooftop; else null. A person who is not Active is never named.
/// </summary>
public sealed record MessageReceivedEvent(Guid MessageId, Guid CustomerId, Guid RooftopId, Guid? AssignedUserId);

/// <summary><c>crm.revocation.escalated</c>: identifiers only.</summary>
public sealed record RevocationEscalatedEvent(Guid RevocationId, Guid? CustomerId, Guid RooftopId);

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
/// <c>crm.sms.system_reply</c>, identifiers only (R36 M2). <see cref="RequestId"/> is the provider idempotency key. The recipient is read by
/// the consumer: for <see cref="SystemSmsKinds.OptOutConfirmation"/> from the OptOut row <see cref="ConsentId"/>, for
/// <see cref="SystemSmsKinds.Help"/> from the <c>crm.SystemSmsRequest</c> row <see cref="SystemSmsRequestId"/>.
/// </summary>
public sealed record SystemSmsRequestedEvent(Guid RequestId, string Kind, Guid RooftopId, Guid? ConsentId = null, Guid? SystemSmsRequestId = null);

/// <summary><c>crm.message.queued</c>: identifiers only; the consumer reads the message row (body, recipient) itself.</summary>
public sealed record MessageQueuedEvent(Guid MessageId);

/// <summary><c>crm.lead.created</c>: a lead row exists (also for a linked duplicate). Plan 4 links <c>FormSubmission.LeadId</c> from it.</summary>
public sealed record LeadCreatedEvent(Guid LeadId, Guid CustomerId, Guid RooftopId, Guid? FormSubmissionId);

/// <summary>
/// <c>crm.lead.assigned</c>: routing picked a salesperson (and possibly a BDC user), or a person assigned the lead. The realtime layer
/// tells the assignee. <see cref="ActorUserId"/> is the signed-in person who caused it: the one who entered the lead by hand (whoever
/// routing then gave it to) or who assigned it; null when no person did (intake from a source, worker processing). The web app does not
/// tell a person of an assignment they caused themselves as news. An id only, as every field here.
/// </summary>
public sealed record LeadAssignedEvent(Guid LeadId, Guid CustomerId, Guid RooftopId, Guid AssignedUserId, Guid? BdcUserId, Guid? ActorUserId);

/// <summary><c>crm.lead.unassigned</c>: no routing rule had an eligible member; the lead waits for a manager.</summary>
public sealed record LeadUnassignedEvent(Guid LeadId, Guid RooftopId);

/// <summary><c>crm.lead.sla_breached</c>: the first-response deadline passed with no response recorded.</summary>
public sealed record LeadSlaBreachedEvent(Guid LeadId, Guid RooftopId, Guid? AssignedUserId);

/// <summary>
/// <c>crm.opportunity.status_changed</c> (Plan 3 Task 9): an opportunity moved stage (including a reopen). Ids plus the two stage
/// names (<c>OpportunityStage</c> as text); the realtime layer forwards only the GUID-valued fields.
/// </summary>
public sealed record OpportunityStatusChangedEvent(Guid OpportunityId, Guid CustomerId, Guid RooftopId, string From, string To, Guid? SalespersonId);

/// <summary>
/// Showroom and up-queue events (Plan 3 Task 14): identifiers only, bound by the realtime layer (<c>crm:crm.showroom.*</c>,
/// <c>crm:crm.upqueue.*</c>) so showroom boards and queue screens refresh through the permission-checked API.
/// </summary>
public static class ShowroomEvents
{
    /// <summary><c>crm.showroom.visit_started</c>: a walk-in was logged (<see cref="ShowroomVisitStartedEvent"/>).</summary>
    public const string VisitStarted = "crm.showroom.visit_started";

    /// <summary><c>crm.showroom.visit_ended</c>: a visit's customer departed (<see cref="ShowroomVisitEndedEvent"/>).</summary>
    public const string VisitEnded = "crm.showroom.visit_ended";

    /// <summary><c>crm.showroom.visit_called</c>: somebody asked a visit's salesperson to come back (<see cref="ShowroomVisitCalledEvent"/>).</summary>
    public const string VisitCalled = "crm.showroom.visit_called";

    /// <summary><c>crm.showroom.visit_handed_over</c>: an open visit has another salesperson (<see cref="ShowroomVisitHandedOverEvent"/>).</summary>
    public const string VisitHandedOver = "crm.showroom.visit_handed_over";

    /// <summary><c>crm.upqueue.changed</c>: a rooftop's up queue changed (members, order or statuses; <see cref="UpQueueChangedEvent"/>).</summary>
    public const string UpQueueChanged = "crm.upqueue.changed";
}

/// <summary>
/// <c>crm.showroom.visit_started</c>: identifiers only. The realtime layer tells <see cref="SalespersonId"/> personally.
/// <see cref="ActorUserId"/> is the signed-in person who logged the visit (null when no person did, and in messages written before the member
/// existed); the web app does not tell a salesperson of a visit they logged themselves as news.
/// </summary>
public sealed record ShowroomVisitStartedEvent(Guid VisitId, Guid RooftopId, Guid SalespersonId, Guid? ActorUserId = null);

/// <summary><c>crm.showroom.visit_ended</c>: identifiers only.</summary>
public sealed record ShowroomVisitEndedEvent(Guid VisitId, Guid RooftopId, Guid? SalespersonId);

/// <summary>
/// <c>crm.showroom.visit_called</c>: identifiers only. The realtime layer tells <see cref="SalespersonId"/>, and nobody else: nothing on a
/// screen changes.
/// </summary>
public sealed record ShowroomVisitCalledEvent(Guid VisitId, Guid RooftopId, Guid SalespersonId, Guid ActorUserId);

/// <summary>
/// <c>crm.showroom.visit_handed_over</c>: identifiers only. The realtime layer tells <see cref="ToUserId"/> and <see cref="FromUserId"/> (null:
/// the visit had no salesperson) personally, except the one who did it (<see cref="ActorUserId"/>).
/// </summary>
public sealed record ShowroomVisitHandedOverEvent(Guid VisitId, Guid RooftopId, Guid? FromUserId, Guid ToUserId, Guid ActorUserId);

/// <summary><c>crm.upqueue.changed</c>: the rooftop only; clients re-read the queue.</summary>
public sealed record UpQueueChangedEvent(Guid RooftopId);
