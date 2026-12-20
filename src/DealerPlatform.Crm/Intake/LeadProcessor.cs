using System.Globalization;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Intake;

public enum LeadProcessingOutcome { Created, Duplicate, AlreadyProcessed }

/// <summary>The lead made from the raw payload (for <see cref="LeadProcessingOutcome.AlreadyProcessed"/>, the one made earlier).</summary>
public sealed record ProcessResult(Guid LeadId, LeadProcessingOutcome Outcome);

/// <summary>
/// Turns a received lead into CRM rows in ONE transaction (Plan 3 Task 7; see <see cref="LeadTransaction"/> for who owns it and how a
/// deadlock is retried):
/// <list type="number">
/// <item>Locks the raw payload row (<c>UPDLOCK</c>): two deliveries of the same lead serialise; one already <c>Processed</c> answers
/// <see cref="LeadProcessingOutcome.AlreadyProcessed"/> and writes nothing.</item>
/// <item>Gets or creates the <see cref="LeadSource"/> named <c>SourceName</c> (one live source per name).</item>
/// <item>Matches or creates the customer (<see cref="CustomerService.CreateFromMatchAsync"/>: missing contact points added, a new
/// customer flagged <c>PossibleDuplicate</c> when the match was ambiguous), then appends the lead's consent as an <c>OptIn</c> row with
/// <c>EvidenceRef = "form:{FormSubmissionId}"</c>.</item>
/// <item>Locks the customer row, then looks for an open duplicate: a <c>New</c> or <c>Working</c> lead of the same customer, rooftop
/// and type received within <see cref="DuplicateWindow"/> (72 h) of this one, before or after (R23). Found: the lead is stored <c>Duplicate</c> with
/// <c>DuplicateOfLeadId</c>, a note goes on the original, and nothing is routed or scheduled.</item>
/// <item>Otherwise the lead is <c>New</c>; a <c>Sales</c> lead also gets an <see cref="Opportunity"/> (<c>New</c>). It is routed
/// (<see cref="LeadRouter"/>); a lead a person entered by hand that routing gives to nobody goes to that person when they may hold leads
/// at the store (CRM daily work Task 6A, <see cref="EnteredByAsync"/>), and its opportunity with it. Then the job
/// <see cref="CrmEvents.FirstResponseDueJob"/> is scheduled at <c>ReceivedAt</c> +
/// <c>TenantSetting "LeadResponseSlaMinutes"</c> (rooftop row first, then tenant; default 15); for a lead released from Held (final review
/// C2, ruling R13) at its release (<c>LeadRawPayload.ReleasedAt</c>, copied to <c>Lead.ReleasedAt</c>) + the SLA instead. Then the lead is enrolled in the matching
/// sales process (<see cref="EnrollmentService.EnrollAsync"/>, Task 13); a duplicate never is.</item>
/// <item>Marks the raw payload <c>Processed</c> and enqueues <c>crm.lead.created</c>, then (not for a duplicate)
/// <c>crm.lead.assigned</c> or <c>crm.lead.unassigned</c>. Payloads carry ids only.</item>
/// </list>
/// <para>
/// <c>Lead.ReceivedAt</c> is the lead's <see cref="LeadReceived.ReceivedAt"/> (ADF <c>requestdate</c>) when present and not later than
/// the raw payload's intake time, else the intake time: a provider cannot push a lead's SLA or duplicate window into the future.
/// </para>
/// Stateless (singleton). The tenant settings are read BEFORE the transaction (a cache miss goes to Redis/SQL), so the transaction holds
/// its locks only for database work. Never logs personal data: ids and outcomes only.
/// </summary>
public sealed class LeadProcessor(
    CustomerService customers, LeadRouter router, EnrollmentService enrollments, ITenantSettingsCache settings, TimeProvider time,
    ILogger<LeadProcessor> logger)
{
    public const string SlaSettingKey = DealerPlatform.Settings.SettingKeys.LeadResponseSlaMinutes;
    public const int DefaultSlaMinutes = 15;

    /// <summary>Longest SLA setting honoured (a week); a larger, zero, negative or non-numeric value falls back to the default.</summary>
    public const int MaxSlaMinutes = 7 * 24 * 60;

    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromHours(72);

    private const int SourceNameMaxLength = 100;
    private const int ConsentSourceMaxLength = 100;

    /// <summary>
    /// Test seam: awaited at named steps inside the transaction (<c>before-customer</c>, <c>after-customer</c>, <c>after-route</c>,
    /// <c>after-schedule</c>, <c>before-events</c>) with the processing context, so tests can fail or deadlock processing midway.
    /// </summary>
    internal Func<string, PlatformDbContext, CancellationToken, Task>? Checkpoint { get; set; }

    /// <summary>
    /// Processes <paramref name="lead"/> (its <c>RawPayloadId</c> names a stored raw payload of the context's tenant) as described on
    /// <see cref="LeadProcessor"/>. Joins the context's current transaction when there is one (consumer, job, or an endpoint that just
    /// stored the raw payload), else runs in its own with deadlock retries.
    /// </summary>
    /// <exception cref="InvalidOperationException">The raw payload does not exist (or is not this tenant's) or was rejected.</exception>
    public Task<ProcessResult> ProcessAsync(PlatformDbContext db, LeadReceived lead, CancellationToken ct) => ProcessAsync(db, lead, null, ct);

    /// <summary>
    /// As <see cref="ProcessAsync(PlatformDbContext, LeadReceived, CancellationToken)"/>, for a lead a person entered by hand
    /// (<paramref name="enteredBy"/>, passed only by <c>LeadService.CreateManualAsync</c>): when routing assigns nobody, the lead goes to
    /// that person (CRM daily work Task 6A, design 6.11). See <see cref="EnteredByAsync"/>.
    /// </summary>
    public async Task<ProcessResult> ProcessAsync(PlatformDbContext db, LeadReceived lead, Guid? enteredBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(lead);
        ArgumentNullException.ThrowIfNull(lead.Person);
        if (lead.RawPayloadId == Guid.Empty)
            throw new ArgumentException("The lead names no raw payload.", nameof(lead));
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Lead processing needs a tenant context.");

        var sla = await SlaAsync(tenantId, lead.RooftopId, ct);
        var result = await LeadTransaction.RunAsync(db, token => ProcessInTransactionAsync(db, tenantId, lead, sla, enteredBy, token), ct);
        logger.LogInformation("Lead {LeadId} from raw payload {RawPayloadId} at rooftop {RooftopId}: {Outcome}.",
            result.LeadId, lead.RawPayloadId, lead.RooftopId, result.Outcome);
        return result;
    }

    private async Task<ProcessResult> ProcessInTransactionAsync(
        PlatformDbContext db, Guid tenantId, LeadReceived lead, TimeSpan sla, Guid? enteredBy, CancellationToken ct)
    {
        // 1. The raw payload row, locked until commit: a second delivery of this lead waits here, then sees Processed.
        var raw = (await db.Database.SqlQuery<RawState>($"""
                SELECT ProcessingStatus, ReceivedAt, Format, Source, ReleasedAt
                FROM crm.LeadRawPayload WITH (UPDLOCK, ROWLOCK)
                WHERE Id = {lead.RawPayloadId} AND IsDeleted = 0
                """).ToListAsync(ct)).SingleOrDefault()
            ?? throw new InvalidOperationException($"Raw lead payload {lead.RawPayloadId} does not exist.");
        switch (Enum.Parse<LeadRawPayloadStatus>(raw.ProcessingStatus))
        {
            case LeadRawPayloadStatus.Processed:
                var earlier = await db.Set<Lead>().IgnoreQueryFilters().AsNoTracking()
                    .Where(l => l.RawPayloadId == lead.RawPayloadId).OrderBy(l => l.CreatedAt).Select(l => l.Id).FirstOrDefaultAsync(ct);
                return new ProcessResult(earlier, LeadProcessingOutcome.AlreadyProcessed);
            case LeadRawPayloadStatus.Rejected:
                throw new InvalidOperationException($"Raw lead payload {lead.RawPayloadId} was rejected at intake; it cannot be processed.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        var intakeAt = DateTime.SpecifyKind(raw.ReceivedAt, DateTimeKind.Utc);
        var receivedAt = lead.ReceivedAt is { } claimed && ToUtc(claimed) < intakeAt ? ToUtc(claimed) : intakeAt;
        // Final review C2 (ruling R13): a lead released from Held starts its first-response clock at its release (a suspension is not the
        // sales team's delay); ReceivedAt stays the true arrival. A lead never held: at its arrival, as before.
        DateTime? releasedAt = raw.ReleasedAt is { } released ? Max(DateTime.SpecifyKind(released, DateTimeKind.Utc), receivedAt) : null;
        var clockStart = releasedAt ?? receivedAt;

        // 2. Source.
        var sourceId = await GetOrCreateSourceAsync(db, tenantId, lead, now, ct);

        // 3. Customer (contact points added now, sorted), saved so the consent check and the row lock below see it.
        await Step("before-customer", db, ct);
        var person = lead.Person;
        var match = await customers.CreateFromMatchAsync(db, new NewCustomer(
            CustomerType.Individual, person.FirstName, person.LastName, null, lead.RooftopId,
            person.Email is { } email ? [new NewEmail(email, ContactLabel.Other, IsPrimary: true)] : [],
            person.Phone is { } phone ? [new NewPhone(phone, ContactLabel.Mobile, IsPrimary: true)] : [],
            Cap(lead.SourceName, SourceNameMaxLength)), ct);
        var customerId = match.CustomerId;
        await db.SaveChangesAsync(ct);

        var consentRefused = false;
        var dealerOptIn = lead.Consent is { } offered ? await DealerOptInAsync(db, lead, raw, offered, ct) : DealerOptIn.None;
        if (dealerOptIn == DealerOptIn.Keeps)
        {
            // Fix round 1 (I2), narrowed by user decision 4: the point's latest row is a dealer opt-in that this third-party consent may not
            // outrank (one Written with evidence, or any one when this consent is not strong). Nothing is written (no consent, no evidence), as START does
            // for an opted-in number (R36).
            logger.LogInformation("Consent on raw lead payload {RawPayloadId} was not recorded: the contact point already has the dealer's opt-in.",
                lead.RawPayloadId);
        }
        else if (lead.Consent is { } consent)
        {
            var thirdParty = IsThirdParty(lead, raw);
            // Final fix wave (F11, ruling R26): proof (and so a qualifying Written opt-in with its evidence) only from an authenticated intake
            // route, the tokened ADF HTTP route (one token per provider). The source name in a lead is the sender's claim; an email-ADF can be
            // sent by anyone who knows the address, so its consent stays without evidence: ineligible.
            var proof = IsStrong(lead, raw, consent);
            var recorded = await customers.RecordConsentAsync(
                db, customerId, consent.Channel, consent.ContactPoint, ConsentStatus.OptIn,
                // R31: a web form's checkbox (it carries the form submission) is Written, and so (Task 8) is a third-party consent that comes
                // with proof (the disclosure shown, plus an IP address or a consent certificate); anything else reaching here is someone relaying
                // what the customer said (staff phone-up or walk-in, a provider without proof), Verbal. The basis never comes from the payload.
                lead.FormSubmissionId is not null || proof ? ConsentBasis.Written : ConsentBasis.Verbal, Cap("lead:" + lead.SourceName, ConsentSourceMaxLength)!,
                lead.FormSubmissionId is { } form ? $"form:{form}" : $"lead-raw:{lead.RawPayloadId}",
                thirdParty ? ConsentCapturedBy.ThirdPartyLead : ConsentCapturedBy.Dealer, ct,
                // Review fix round 1 (I1): a strong consent written over a weaker dealer opt-in is recorded at its arrival (server time), so it
                // becomes the point's latest row even when the dealer's row is newer than the date the provider claims; the claimed date stays on
                // the evidence. Otherwise the consent's own date, as before.
                dealerOptIn == DealerOptIn.Outranked || consent.CapturedAt == default ? null : consent.CapturedAt);
            // Spec 7.9 safeguard 2: the proof, written once beside the consent (ruling R12). Without it the consent stays ineligible for
            // automated and marketing texts.
            if (proof && recorded.Id is { } consentId)
                db.Add(new ConsentEvidence
                {
                    TenantId = tenantId, ConsentId = consentId, DisclosureText = Cap(consent.TextShown, ConsentEvidence.MaxDisclosureLength)!,
                    // When the consumer agreed, as the provider reported it (never later than now); the consent row's time when none was given.
                    CapturedAt = consent.CapturedAt == default
                        ? db.Set<ContactConsent>().Local.Single(c => c.Id == consentId).CapturedAt
                        : Min(ToUtc(consent.CapturedAt), now),
                    IpAddress = Cap(consent.IpAddress, ConsentEvidence.MaxIpAddressLength),
                    CertificateRef = Cap(consent.CertificateRef, ConsentEvidence.MaxCertificateRefLength), LeadSourceId = sourceId,
                });
            if (recorded.Errors.Count > 0)
                logger.LogWarning("Consent on raw lead payload {RawPayloadId} was not recorded (fields {Fields}).",
                    lead.RawPayloadId, string.Join(",", recorded.Errors.Keys));
            // U2, final review I2: a relayed (Verbal) opt-in never overrides the customer's opt-out. The lead is kept; a note says why.
            consentRefused = recorded.Refused is not null;
            if (consentRefused)
                logger.LogInformation("Consent on raw lead payload {RawPayloadId} was not recorded: the contact point is opted out.", lead.RawPayloadId);
        }

        await Step("after-customer", db, ct);

        // 4. Open duplicate? The customer row lock makes concurrent leads of one customer take turns here, so two simultaneous inquiries
        //    cannot both become the open lead.
        await db.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Customer WITH (UPDLOCK, ROWLOCK) WHERE Id = {customerId}", ct);
        //    Two-sided (R23): a lead processed after a newer one (redelivery after a deadlock, a backdated requestdate) still finds it.
        var windowStart = receivedAt - DuplicateWindow;
        var windowEnd = receivedAt + DuplicateWindow;
        var original = await db.Set<Lead>().AsNoTracking()
            .Where(l => l.CustomerId == customerId && l.RooftopId == lead.RooftopId && l.Type == lead.Type
                        && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working)
                        && l.ReceivedAt >= windowStart && l.ReceivedAt <= windowEnd)
            .OrderBy(l => l.ReceivedAt).ThenBy(l => l.Id)
            .Select(l => (Guid?)l.Id).FirstOrDefaultAsync(ct);

        var row = new Lead
        {
            Id = Guid.NewGuid(), TenantId = tenantId, RooftopId = lead.RooftopId, CustomerId = customerId, LeadSourceId = sourceId,
            Type = lead.Type, Status = original is null ? LeadStatus.New : LeadStatus.Duplicate, DuplicateOfLeadId = original,
            ReceivedAt = receivedAt, ReleasedAt = releasedAt, RawPayloadId = lead.RawPayloadId, DesiredYear = lead.Vehicle?.Year, DesiredMake = lead.Vehicle?.Make,
            DesiredModel = lead.Vehicle?.Model, TradeInDescription = lead.TradeIn,
        };
        db.Add(row);
        if (!string.IsNullOrWhiteSpace(lead.Comments))
            db.Add(new Activity
            {
                TenantId = tenantId, CustomerId = customerId, LeadId = row.Id, Kind = ActivityKind.Note, Direction = Direction.Inbound,
                Body = lead.Comments, OccurredAt = receivedAt,
            });

        if (consentRefused)
            db.Add(new Activity
            {
                TenantId = tenantId, CustomerId = customerId, LeadId = row.Id, Kind = ActivityKind.Note, Direction = null,
                Body = $"The {lead.Consent!.Channel} opt-in on this lead was not recorded: the customer opted out of that channel. Only the customer can opt back in.",
                OccurredAt = now,
            });

        RouteResult? route = null;
        Guid? assignee = null;
        if (original is { } originalId)
        {
            db.Add(new Activity
            {
                TenantId = tenantId, CustomerId = customerId, LeadId = originalId, Kind = ActivityKind.Note, Direction = Direction.Inbound,
                Body = $"Another inquiry from this customer arrived and was linked as duplicate lead {row.Id}.", OccurredAt = now,
            });
        }
        else
        {
            // 5. Opportunity for sales leads; 6. routing; 7. the first-response SLA.
            Opportunity? opportunity = null;
            if (lead.Type == LeadType.Sales)
            {
                opportunity = Pipeline.OpportunityService.Create(db, tenantId, lead.RooftopId, customerId, row.Id, OpportunityStage.New, null);
            }

            route = await router.RouteAsync(db, lead.RooftopId, lead.Category, lead.Type, sourceId, ct);
            assignee = route.AssignedUserId ?? await EnteredByAsync(db, raw, lead.RooftopId, enteredBy, ct);
            row.AssignedUserId = assignee;
            row.BdcUserId = route.BdcUserId;
            opportunity?.SalespersonId = assignee;
            await Step("after-route", db, ct);

            // On this context's connection and transaction (SqlJobScheduler wraps exactly that), whoever owns the transaction.
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, row.Id, clockStart + sla, ct);
            await Step("after-schedule", db, ct);

            // 7b. Sales process (Task 13): only a New lead (never a linked duplicate, which takes this other branch) is enrolled, in
            //     this transaction. The lead row is saved first: enrolling locks and reads it.
            await db.SaveChangesAsync(ct);
            await enrollments.EnrollAsync(db, row.Id, null, ct);
        }

        // 8. Processed (with the rows above, or not at all).
        var actor = db.Tenant.UserId;
        await db.Set<LeadRawPayload>().Where(r => r.Id == lead.RawPayloadId).ExecuteUpdateAsync(u => u
            .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Processed)
            .SetProperty(r => r.UpdatedAt, now)
            .SetProperty(r => r.UpdatedBy, actor), ct);

        // 9-10. Events, ids only.
        await Step("before-events", db, ct);
        db.Outbox.Enqueue(CrmEvents.LeadCreated, new LeadCreatedEvent(row.Id, customerId, lead.RooftopId, lead.FormSubmissionId), lead.RooftopId);
        if (route is not null)
        {
            if (assignee is { } assignedTo)
                db.Outbox.Enqueue(CrmEvents.LeadAssigned,
                    new LeadAssignedEvent(row.Id, customerId, lead.RooftopId, assignedTo, route.BdcUserId, ActorUserId: enteredBy), lead.RooftopId);
            else
                db.Outbox.Enqueue(CrmEvents.LeadUnassigned, new LeadUnassignedEvent(row.Id, lead.RooftopId), lead.RooftopId);
        }

        return new ProcessResult(row.Id, original is null ? LeadProcessingOutcome.Created : LeadProcessingOutcome.Duplicate);
    }

    /// <summary>
    /// CRM daily work Task 6A (design 6.11, the owner's decision): who gets a lead routing gave to nobody. The person who entered it, when
    /// it was entered by hand (<paramref name="enteredBy"/> passed, and the raw payload is the <c>manual</c> format only manual entry
    /// writes) and that person may hold leads at the store: <see cref="LeadRouter.IsEligibleAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/>,
    /// the check <c>POST /api/leads/{id}/assign</c> applies (active, <c>lead.write</c> at the store, read from the tables). Otherwise
    /// nobody, as before. Never a BDC user. One plain read of the platform user and role tables (the ones routing reads when a rule matches); no lock hint.
    /// </summary>
    private static async Task<Guid?> EnteredByAsync(PlatformDbContext db, RawState raw, Guid rooftopId, Guid? enteredBy, CancellationToken ct) =>
        enteredBy is { } person && raw.Format == ManualFormat && await LeadRouter.IsEligibleAsync(db, person, rooftopId, ct) ? person : null;

    /// <summary>The raw payload format of manual entry (<c>LeadService.CreateManualAsync</c>), the only one written by a person.</summary>
    private const string ManualFormat = "manual";

    /// <summary>
    /// The live source with the lead's name (case per the column collation), created with the lead's category when there is none. The
    /// common path is a plain read (no lock held); only a missing source takes a key-range lock on <c>UX_LeadSource_Tenant_Name</c> to
    /// insert it once, so concurrent first leads of a new source do not both create it.
    /// </summary>
    private static async Task<Guid> GetOrCreateSourceAsync(PlatformDbContext db, Guid tenantId, LeadReceived lead, DateTime now, CancellationToken ct)
    {
        var name = Cap(lead.SourceName, SourceNameMaxLength) ?? "Unknown";
        var existing = await db.Set<LeadSource>().AsNoTracking().Where(s => s.Name == name).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (existing is { } id)
            return id;

        var category = lead.Category.ToString();
        var actor = db.Tenant.UserId;
        await db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM crm.LeadSource WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = {tenantId} AND Name = {name} AND IsDeleted = 0)
                INSERT crm.LeadSource (Id, TenantId, Name, Category, IsDeleted, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {name}, {category}, 0, {now}, {now}, {actor}, {actor});
            """, ct);
        return await db.Set<LeadSource>().AsNoTracking().Where(s => s.Name == name).Select(s => s.Id).FirstAsync(ct);
    }

    /// <summary><see cref="SlaSettingKey"/> for the rooftop (its own row first, then the tenant's), in minutes; default 15.</summary>
    private async Task<TimeSpan> SlaAsync(Guid tenantId, Guid rooftopId, CancellationToken ct)
    {
        var sla = ResponseSla(await settings.GetAsync(tenantId, ct), rooftopId, out var invalid);
        if (!invalid)
            return sla;
        logger.LogWarning("Setting {Key} of tenant {TenantId} (rooftop {RooftopId}) is not a number of minutes in 1..{Max}; using {Default}.",
            SlaSettingKey, tenantId, rooftopId, MaxSlaMinutes, DefaultSlaMinutes);
        return TimeSpan.FromMinutes(DefaultSlaMinutes);
    }

    /// <summary>
    /// The first-response SLA in effect at <paramref name="rooftopId"/> in <paramref name="snapshot"/>: <see cref="SlaSettingKey"/>
    /// (the rooftop's row first, then the tenant's) in minutes, 1..<see cref="MaxSlaMinutes"/>; missing, or not such a number
    /// (<paramref name="invalidSetting"/> true), <see cref="DefaultSlaMinutes"/>. Shared by lead processing and the dashboard (Task 17).
    /// </summary>
    public static TimeSpan ResponseSla(TenantSettingsSnapshot snapshot, Guid rooftopId, out bool invalidSetting)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        invalidSetting = false;
        var value = snapshot.Setting(SlaSettingKey, rooftopId);
        if (value is null)
            return TimeSpan.FromMinutes(DefaultSlaMinutes);
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes is > 0 and <= MaxSlaMinutes)
            return TimeSpan.FromMinutes(minutes);
        invalidSetting = true;
        return TimeSpan.FromMinutes(DefaultSlaMinutes);
    }

    private Task Step(string name, PlatformDbContext db, CancellationToken ct) => Checkpoint?.Invoke(name, db, ct) ?? Task.CompletedTask;

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// Final fix wave (F11): the raw payload source of the tokened ADF HTTP route (<c>POST /intake/adf/{token}</c>), the one authenticated
    /// third-party intake route: only its leads' consent may carry proof (<see cref="ConsentEvidence"/>).
    /// </summary>
    public const string AuthenticatedAdfSource = "adf-http";

    /// <summary>
    /// The raw payload formats whose consent is the dealer's own (Plan 4 Task 8): staff entry, the dealer's website forms, its own SMS line.
    /// Every other format (ADF by HTTP or email, a reprocessed email-ADF stored as <c>email</c>) is third-party: the same deny-list as the
    /// <c>CrmConsentCapturedBy</c> backfill (fix round 1, M4).
    /// </summary>
    public static readonly IReadOnlySet<string> DealerFormats = new HashSet<string>(["manual", "form", "sms"], StringComparer.Ordinal);

    /// <summary>
    /// Plan 4 Task 8 (U-P4-7): whether the lead's consent arrived with a third-party lead. Decided by the stored raw payload's format, never by
    /// a payload field; a lead that carries the dealer website's form submission is the dealer's own (as the backfill decides: form:{id}).
    /// </summary>
    private static bool IsThirdParty(LeadReceived lead, RawState raw) => !DealerFormats.Contains(raw.Format) && lead.FormSubmissionId is null;

    /// <summary>
    /// User decision 4: a <b>strong</b> third-party consent, the only kind that is written with proof (Final fix wave F11, ruling R26): it
    /// came with a third-party lead on the authenticated tokened ADF HTTP route (<see cref="AuthenticatedAdfSource"/>) and carries proof
    /// (<see cref="HasProof"/>: the disclosure, plus an IP address or a certificate), so it is recorded <c>Written</c> with a
    /// <see cref="ConsentEvidence"/> row. An email-ADF, or a lead without proof, is weak (recorded <c>Verbal</c>, no evidence).
    /// </summary>
    private static bool IsStrong(LeadReceived lead, RawState raw, LeadConsent consent) =>
        IsThirdParty(lead, raw) && raw.Source == AuthenticatedAdfSource && HasProof(consent);

    /// <summary>
    /// Fix round 1 (I2), narrowed by user decision 4: for a third-party consent, takes the point's consent lock (held to commit, as
    /// <c>RecordConsentAsync</c> takes it) and answers whether the point's latest row is a dealer opt-in this consent must not outrank: a
    /// dealer opt-in that is Written with evidence (<see cref="ConsentPolicy.IsProvenWritten"/>: a non-empty <c>EvidenceRef</c>) always wins;
    /// any other dealer opt-in (Verbal, InboundInitiated, or Written without evidence) wins only over a weak third-party consent
    /// (<see cref="IsStrong"/>). A strong one is written at arrival time and becomes the latest row. Opt-outs are not decided here:
    /// <c>RecordConsentAsync</c> refuses any third-party opt-in over an opt-out.
    /// </summary>
    private static async Task<DealerOptIn> DealerOptInAsync(PlatformDbContext db, LeadReceived lead, RawState raw, LeadConsent consent, CancellationToken ct)
    {
        if (!IsThirdParty(lead, raw) || !Enum.IsDefined(consent.Channel))
            return DealerOptIn.None;
        var point = consent.Channel == ContactChannel.Email ? ContactPoints.NormalizeEmail(consent.ContactPoint ?? "") : ContactPoints.NormalizePhone(consent.ContactPoint ?? "");
        if (point is null)
            return DealerOptIn.None;
        await ContactPointLock.AcquireAsync(db, consent.Channel, point, ct);
        var latest = await ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().Where(c => c.Channel == consent.Channel && c.ContactPoint == point))
            .AsNoTracking().Select(c => new { c.Status, c.CapturedBy, c.Basis, c.EvidenceRef }).FirstOrDefaultAsync(ct);
        if (latest is not { Status: ConsentStatus.OptIn, CapturedBy: ConsentCapturedBy.Dealer })
            return DealerOptIn.None;
        return ConsentPolicy.IsProvenWritten(latest.Basis, latest.EvidenceRef) || !IsStrong(lead, raw, consent) ? DealerOptIn.Keeps : DealerOptIn.Outranked;
    }

    /// <summary>What <see cref="DealerOptInAsync"/> found: no dealer opt-in as the latest row (or not a third-party consent); one this consent may
    /// not outrank (nothing is written); or a weaker one (not Written with evidence) a strong consent outranks (written at arrival time, review fix round 1 I1).</summary>
    private enum DealerOptIn { None, Keeps, Outranked }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>Whether a third-party consent carries proof (spec 7.9): the disclosure text shown, and an IP address or a certificate reference.</summary>
    private static bool HasProof(LeadConsent consent) =>
        !string.IsNullOrWhiteSpace(consent.TextShown)
        && (!string.IsNullOrWhiteSpace(consent.IpAddress) || !string.IsNullOrWhiteSpace(consent.CertificateRef));

    private static string? Cap(string? value, int max)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s))
            return null;
        return s.Length <= max ? s : s[..max].TrimEnd();
    }

    private sealed record RawState(string ProcessingStatus, DateTime ReceivedAt, string Format, string Source, DateTime? ReleasedAt);
}
