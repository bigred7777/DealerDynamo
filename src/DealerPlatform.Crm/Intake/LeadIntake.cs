using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// One received lead, as an intake endpoint hands it over (ruling R2). <see cref="Raw"/> is the body exactly as received.
/// Either <see cref="Parsed"/> (its <c>RawPayloadId</c> is ignored: intake sets it) or, when parsing failed, <see cref="RejectReason"/>
/// (a fixed reason code such as the parser's, never input text). <see cref="ProviderLeadId"/>, when the provider gave one, identifies
/// the lead for deduplication instead of the bytes.
/// </summary>
public sealed record IntakeInput(
    Guid RooftopId, string Format, string Source, byte[] Raw, LeadReceived? Parsed, string? RejectReason, string? ProviderLeadId);

/// <summary>
/// The stored raw payload: <see cref="AlreadyReceived"/> when its dedupe key was stored before (nothing new was written).
/// <see cref="Lead"/> is the parsed lead with <c>RawPayloadId</c> set, for a newly stored, parsed payload (ruling R3: a caller that
/// does not enqueue hands it to <see cref="LeadProcessor"/> in the same transaction); null otherwise, and null for a newly stored
/// <see cref="LeadRawPayloadStatus.Held"/> payload (nobody processes it until it is released). <see cref="TenantClosed"/> (Plan 5
/// Task 5): intake gated on the account status refused a Closed tenant; nothing was stored or looked up (<see cref="RawPayloadId"/> is
/// <see cref="Guid.Empty"/>, the other members are meaningless). Callers answer it as they answer an unknown address.
/// </summary>
public sealed record IntakeResult(
    Guid RawPayloadId, bool AlreadyReceived, LeadRawPayloadStatus Status = LeadRawPayloadStatus.Received, LeadReceived? Lead = null,
    bool TenantClosed = false)
{
    /// <summary>The refusal for a Closed tenant.</summary>
    public static readonly IntakeResult Closed = new(Guid.Empty, false, TenantClosed: true);
}

/// <summary>
/// How <see cref="LeadIntake.AcceptAsync(PlatformDbContext, IntakeInput, IntakeOptions, CancellationToken)"/> treats a lead (Plan 5
/// Task 5: the hold is an explicit choice of the caller, not inferred from <see cref="Enqueue"/>).
/// </summary>
/// <param name="Enqueue">Enqueue <c>crm.lead.received</c> (and schedule the reconcile job) for a newly stored parsed lead; false: the
/// caller processes <see cref="IntakeResult.Lead"/> itself in the same transaction.</param>
/// <param name="GateOnTenantStatus">Read the tenant's status first, under the shared tenant-row lock
/// (<see cref="LeadIntake.TenantStatusLockedAsync"/>): Closed → <see cref="IntakeResult.Closed"/> (nothing stored); Suspended → a parsed
/// lead is stored <see cref="LeadRawPayloadStatus.Held"/> (no event, no reconcile job, no <see cref="IntakeResult.Lead"/>) for
/// <see cref="HeldLeadReleaseJobHandler"/>. False: no status read, no lock (manual entry).</param>
public sealed record IntakeOptions(bool Enqueue, bool GateOnTenantStatus)
{
    /// <summary>Public intake (ADF over HTTP, lead email): enqueued; held while Suspended, refused while Closed.</summary>
    public static readonly IntakeOptions Provider = new(Enqueue: true, GateOnTenantStatus: true);

    /// <summary>Manual entry by staff: processed by the caller, never gated (staff cannot sign in while the dealer is inactive).</summary>
    public static readonly IntakeOptions Manual = new(Enqueue: false, GateOnTenantStatus: false);

    /// <summary>
    /// An inbound message from an unknown or ambiguous sender (<c>InboundMessageService</c>): processed by the caller while active; held
    /// while Suspended (the caller already holds the tenant-row lock; taking it again is a no-op), refused while Closed.
    /// </summary>
    public static readonly IntakeOptions InboundMessage = new(Enqueue: false, GateOnTenantStatus: true);
}

/// <summary>
/// Stores received leads before anything else happens to them (Plan 3 Task 7): a provider gets its 2xx only once the raw payload is
/// durable, and processing runs later from <c>crm.lead.received</c> (consumer <c>crm-leads</c>).
/// <para>
/// <b>Dedupe key.</b> <c>DedupeKey = lower-case hex(SHA-256(x))</c> where <c>x</c> is the UTF-8 bytes of <see cref="IntakeInput.ProviderLeadId"/>
/// when present and the input parsed (ADF gives <c>"{source}:{id}"</c>, ruling R19), else the canonical raw bytes. A rejected input
/// always keys on its bytes (R24), so a corrected resend under the same provider id is stored and processed, not deduped against the
/// rejected row. <b>Canonical means the exact bytes as
/// received</b> (ruling R2): no XML or whitespace normalisation, no re-encoding. A provider that resends the identical payload (retry,
/// duplicate email, double click) hits the same key; one that re-serialises it differently (new timestamp, attribute order) is only
/// caught when it carries a lead id. The key is unique per tenant (soft-deleted rows included), so a resend returns the first row with
/// <see cref="IntakeResult.AlreadyReceived"/> and writes no second outbox row.
/// </para>
/// <para>
/// <b>Concurrency.</b> The key is looked up with <c>UPDLOCK, HOLDLOCK</c> (a key-range lock on the unique index), so two identical
/// leads arriving at once serialise: the second waits for the first to commit and then finds its row.
/// </para>
/// <para>
/// <b>Reconcile (R24).</b> A stored, parsed lead keeps its <c>LeadReceived</c> JSON in <c>ParsedJson</c>; when intake enqueues it also
/// schedules <see cref="CrmEvents.ReconcileJob"/> (refId = raw id) 15 minutes on, in the same transaction, so a lead whose event was
/// lost or keeps failing is re-enqueued by <see cref="LeadReconcileJobHandler"/>. A caller that does not enqueue is processed in
/// the caller's transaction and schedules none.
/// </para>
/// <para>
/// <b>Account status (Plan 5 Tasks 4 and 5).</b> With <see cref="IntakeOptions.GateOnTenantStatus"/> (public intake, inbound messages
/// from an unknown sender), the tenant's status is read first with a shared lock on the tenant row held until commit
/// (<see cref="TenantStatusLockedAsync"/>). Closed: refused (<see cref="IntakeResult.Closed"/>, nothing stored), so a dealer closed
/// between an endpoint's own status check and intake leaves no row that can never be released. Suspended: a parsed lead is stored
/// <see cref="LeadRawPayloadStatus.Held"/> (no event, no reconcile job) for <see cref="HeldLeadReleaseJobHandler"/>; a rejected one is
/// stored <c>Rejected</c> as always. Because of the lock a status change waits for the intake in progress: a lead stored Received just
/// before a suspension is held by <see cref="LeadReceivedHandler"/>, and one stored Held just before a reactivation is committed before
/// the release job (scheduled with the reactivation) can scan. Manual entry (<see cref="IntakeOptions.Manual"/>) is not gated.
/// </para>
/// Stateless (singleton). Works on the caller's context, in the caller's transaction when there is one (endpoint that processes in
/// the same transaction), else in its own.
/// </summary>
public sealed class LeadIntake(TimeProvider time)
{
    /// <summary>The <see cref="IntakeInput.Format"/> values accepted.</summary>
    public static readonly IReadOnlySet<string> Formats = new HashSet<string>(["adf", "form", "manual", "email", "sms"], StringComparer.Ordinal);

    public const int MaxSourceLength = 40;
    public const int MaxRejectReasonLength = 200;

    /// <summary>Prefix of a stored payload whose bytes are base64 (bytes that are not UTF-8, or text that starts with this prefix).</summary>
    public const string Base64Prefix = "base64:";

    /// <summary>How <c>LeadRawPayload.ParsedJson</c> is written: as the outbox writes the event payload (web JSON).</summary>
    internal static readonly JsonSerializerOptions ParsedJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Public intake: <see cref="AcceptAsync(PlatformDbContext, IntakeInput, IntakeOptions, CancellationToken)"/> with <see cref="IntakeOptions.Provider"/>.</summary>
    public Task<IntakeResult> AcceptAsync(PlatformDbContext db, IntakeInput input, CancellationToken ct) => AcceptAsync(db, input, IntakeOptions.Provider, ct);

    /// <summary>
    /// Stores the raw payload (or finds it by dedupe key) and, for a newly stored parsed lead with <see cref="IntakeOptions.Enqueue"/>,
    /// enqueues <c>crm.lead.received</c> with the lead (<c>RawPayloadId</c> set) in the same transaction. A rejected parse is stored
    /// <c>Rejected</c> with its reason and enqueues nothing. Without <see cref="IntakeOptions.Enqueue"/> (ruling R3) the caller processes
    /// <see cref="IntakeResult.Lead"/> itself in the same transaction and nothing is enqueued. With
    /// <see cref="IntakeOptions.GateOnTenantStatus"/>: a Closed tenant is refused (<see cref="IntakeResult.Closed"/>), and a parsed lead
    /// of a Suspended tenant is stored <c>Held</c> instead (no event, no reconcile job, <see cref="IntakeResult.Lead"/> null); a resend of
    /// it is <see cref="IntakeResult.AlreadyReceived"/> with status <c>Held</c>.
    /// </summary>
    /// <exception cref="ArgumentException">An unknown format, a source over 40 characters, or neither a parsed lead nor a reason.</exception>
    public async Task<IntakeResult> AcceptAsync(PlatformDbContext db, IntakeInput input, IntakeOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(options);
        Validate(input);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Lead intake needs a tenant context.");
        // R24: a rejected payload is keyed on its bytes only, so the provider's corrected resend with the same lead id is a new row.
        var key = DedupeKey(input.Parsed is null ? null : input.ProviderLeadId, input.Raw);

        return await LeadTransaction.RunAsync(db, async token =>
        {
            // First, before any other lock (the same order as the consumer, the release job and inbound messages): the tenant's
            // status, locked shared until commit.
            var hold = false;
            if (options.GateOnTenantStatus)
            {
                var status = await TenantStatusLockedAsync(db, tenantId, token);
                if (status == TenantStatus.Closed)
                    return IntakeResult.Closed;
                hold = input.Parsed is not null && !TenantAvailability.IsActive(status);
            }

            // Key-range lock on the unique index: an identical lead arriving now waits here for this transaction, then sees the row.
            var existing = (await db.Database.SqlQuery<ExistingRaw>($"""
                    SELECT Id, ProcessingStatus
                    FROM crm.LeadRawPayload WITH (UPDLOCK, HOLDLOCK)
                    WHERE TenantId = {tenantId} AND DedupeKey = {key}
                    """).ToListAsync(token)).SingleOrDefault();
            if (existing is not null)
                return new IntakeResult(existing.Id, true, Enum.Parse<LeadRawPayloadStatus>(existing.ProcessingStatus));

            var rejected = input.Parsed is null;
            var raw = new LeadRawPayload
            {
                Id = Guid.NewGuid(), TenantId = tenantId, RooftopId = input.RooftopId, Format = input.Format, Source = input.Source, Payload = EncodePayload(input.Raw),
                ReceivedAt = time.GetUtcNow().UtcDateTime, DedupeKey = key,
                ProcessingStatus = rejected ? LeadRawPayloadStatus.Rejected : hold ? LeadRawPayloadStatus.Held : LeadRawPayloadStatus.Received,
                RejectReason = rejected ? input.RejectReason : null,
            };
            db.Add(raw);
            if (rejected)
                return new IntakeResult(raw.Id, false, LeadRawPayloadStatus.Rejected);

            var lead = input.Parsed! with { RawPayloadId = raw.Id };
            raw.ParsedJson = JsonSerializer.Serialize(lead, ParsedJsonOptions);
            if (hold)
                return new IntakeResult(raw.Id, false, LeadRawPayloadStatus.Held);
            if (options.Enqueue)
            {
                db.Outbox.Enqueue(LeadReceived.RoutingKey, lead, lead.RooftopId);
                // R24: if crm.lead.received is lost or keeps failing, the reconcile job re-enqueues it from ParsedJson.
                await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.ReconcileJob, raw.Id, raw.ReceivedAt + LeadReconcileJobHandler.Interval, token);
            }
            return new IntakeResult(raw.Id, false, LeadRawPayloadStatus.Received, lead);
        }, ct);
    }

    /// <summary>
    /// The status of <paramref name="tenantId"/> (the context's tenant), read with a shared lock on its <c>platform.Tenant</c> row
    /// (<c>HOLDLOCK</c>) that lasts until the context's transaction ends, so <c>platform.usp_SetTenantStatus</c> (which updates that row)
    /// waits for it. Take it before any other lock in the transaction. Outside a transaction the lock ends with the statement.
    /// </summary>
    internal static async Task<TenantStatus> TenantStatusLockedAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var statuses = await db.Database.SqlQuery<string>($"""
                SELECT Status AS Value FROM platform.Tenant WITH (HOLDLOCK, ROWLOCK) WHERE Id = {tenantId}
                """).ToListAsync(ct);
        return statuses.Count == 1
            ? Enum.Parse<TenantStatus>(statuses[0])
            : throw new InvalidOperationException("The context's tenant was not found.");
    }

    /// <summary>Lower-case hex SHA-256 of the provider lead id's UTF-8 bytes when given, else of <paramref name="raw"/> as received.</summary>
    public static string DedupeKey(string? providerLeadId, byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var hash = string.IsNullOrEmpty(providerLeadId) ? SHA256.HashData(raw) : SHA256.HashData(Encoding.UTF8.GetBytes(providerLeadId));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// The text stored in <c>LeadRawPayload.Payload</c> (nvarchar) for <paramref name="raw"/>, losslessly: the bytes decoded as strict
    /// UTF-8 (a BOM is kept as U+FEFF), or <see cref="Base64Prefix"/> + base64 when they are not valid UTF-8 or the text itself starts
    /// with that prefix. <see cref="DecodePayload"/> gives the exact bytes back.
    /// </summary>
    public static string EncodePayload(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        try
        {
            var text = StrictUtf8.GetString(raw);
            if (!text.StartsWith(Base64Prefix, StringComparison.Ordinal))
                return text;
        }
        catch (DecoderFallbackException)
        {
        }

        return Base64Prefix + Convert.ToBase64String(raw);
    }

    /// <summary>The bytes <see cref="EncodePayload"/> stored.</summary>
    public static byte[] DecodePayload(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored.StartsWith(Base64Prefix, StringComparison.Ordinal)
            ? Convert.FromBase64String(stored[Base64Prefix.Length..])
            : StrictUtf8.GetBytes(stored);
    }

    private static void Validate(IntakeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Raw, nameof(input));
        if (input.Format is null || !Formats.Contains(input.Format))
            throw new ArgumentException("Format must be adf, form, manual, email or sms.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.Source) || input.Source.Length > MaxSourceLength)
            throw new ArgumentException($"Source is required, at most {MaxSourceLength} characters.", nameof(input));
        if (input.Parsed is null && string.IsNullOrWhiteSpace(input.RejectReason))
            throw new ArgumentException("A payload without a parsed lead needs a reject reason.", nameof(input));
        if (input.RejectReason?.Length > MaxRejectReasonLength)
            throw new ArgumentException($"A reject reason is at most {MaxRejectReasonLength} characters.", nameof(input));
        if (input.Parsed is { } parsed && parsed.RooftopId != input.RooftopId)
            throw new ArgumentException("The parsed lead belongs to another rooftop than the input.", nameof(input));
    }

    private sealed record ExistingRaw(Guid Id, string ProcessingStatus);
}
