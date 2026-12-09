using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>The outcome of an <see cref="OnboardingService"/> write. Messages never contain a submitted value.</summary>
public abstract record OnboardingWriteResult
{
    private OnboardingWriteResult() { }

    /// <summary>Saved. <see cref="RowId"/> is the step row (or, for a profile, the profile row); <see cref="RowVersion"/> its new version (the ETag).</summary>
    public sealed record Ok(Guid RowId, byte[] RowVersion) : OnboardingWriteResult;

    /// <summary>A request field is not valid (<see cref="Field"/> is the JSON path, e.g. <c>contact.email</c>).</summary>
    public sealed record Invalid(string Field, string Message) : OnboardingWriteResult;

    /// <summary>No such rooftop in the context's tenant (404).</summary>
    public sealed record RooftopNotFound : OnboardingWriteResult;

    /// <summary>The row exists and the caller sent no expected version (428).</summary>
    public sealed record PreconditionRequired : OnboardingWriteResult;

    /// <summary>The expected version is not the row's, or names one when there is no row, or the row was created concurrently (412).</summary>
    public sealed record PreconditionFailed : OnboardingWriteResult;

    /// <summary>Done was asked while <see cref="BlockingStep"/>, an earlier step of the same track and unit, is not Done (409 <c>onboarding-out-of-order</c>).</summary>
    public sealed record OutOfOrder(string BlockingStep) : OnboardingWriteResult;

    /// <summary><c>SmsBrand/business-profile</c> Done was asked while the unit has no stored business profile (409 <c>onboarding-profile-missing</c>).</summary>
    public sealed record ProfileMissing : OnboardingWriteResult;

    /// <summary>
    /// Plan 4 Task 12 fix round 2 (M5): the profile cannot be changed while Twilio reviews it (its <c>business-profile</c> step is
    /// WaitingOnProvider) (409 <c>business-profile-in-review</c>).
    /// </summary>
    public sealed record ProfileInReview : OnboardingWriteResult;

    /// <summary>A rooftop brand unit cannot be reverted: its <c>SmsBrand/brand</c> step is Done (409 <c>onboarding-brand-registered</c>).</summary>
    public sealed record BrandRegistered : OnboardingWriteResult;

    /// <summary>
    /// Plan 4 Task 12 (carried requirement 4): a rooftop brand unit cannot be reverted while it holds provider objects (any of its SmsBrand rows has a
    /// ProviderRef: <see cref="OnboardingService.RevertProviderObjects"/>) or its brand is being registered (<c>brand</c> InProgress or
    /// WaitingOnProvider: <see cref="OnboardingService.RevertBrandInProgress"/>) (409 <c>onboarding-brand-submitted</c>).
    /// </summary>
    public sealed record BrandSubmitted(string ReasonCode) : OnboardingWriteResult;

    /// <summary>A rooftop brand unit was reverted: the step rows deleted (<see cref="Steps"/>, possibly none) and whether a profile was deleted.</summary>
    public sealed record Reverted(IReadOnlyList<string> Steps, bool HadProfile) : OnboardingWriteResult;
}

/// <summary>
/// An optimistic-concurrency check for a write from the API: <see cref="IfMatch"/> is the version the client holds, or null when it sent none.
/// An existing row needs it (else <see cref="OnboardingWriteResult.PreconditionRequired"/>); a missing row must not be named
/// (else <see cref="OnboardingWriteResult.PreconditionFailed"/>). Internal callers pass no precondition at all and write unconditionally.
/// </summary>
public sealed record OnboardingPrecondition(byte[]? IfMatch);

/// <summary>A business profile as submitted (raw strings; <see cref="OnboardingService.ValidateProfile"/> checks and normalises).</summary>
public sealed record BusinessProfileInput(string? LegalName, string? Ein, BusinessAddressInput? Address, BusinessContactInput? Contact, string? Website);

public sealed record BusinessAddressInput(string? Street, string? City, string? State, string? PostalCode);

public sealed record BusinessContactInput(string? FirstName, string? LastName, string? Email, string? Phone);

/// <summary>
/// A validated, normalised business profile: <see cref="Ein"/> is 9 digits, <see cref="State"/> an upper-case USPS code, <see cref="ContactEmail"/>
/// lower case, <see cref="ContactPhone"/> E.164.
/// </summary>
public sealed record BusinessProfile(
    string LegalName, string Ein, string Street, string City, string State, string PostalCode,
    string ContactFirstName, string ContactLastName, string ContactEmail, string ContactPhone, string? Website);

/// <summary>A step as the ops overview shows it. Unwritten steps are NotStarted with no row (null id and version).</summary>
public sealed record OnboardingStepView(
    string Step, OnboardingStepStatus Status, Guid? Id, string? ProviderRef, string? LastError, DateTime? UpdatedAt, string? UpdatedBy,
    byte[]? RowVersion, bool? HasProfile, byte[]? ProfileRowVersion, int? ThroughputPerMinute = null, bool Adopted = false);

/// <summary>One unit of a track: the group (null rooftop) or a rooftop.</summary>
public sealed record OnboardingUnitView(Guid? RooftopId, IReadOnlyList<OnboardingStepView> Steps);

public sealed record OnboardingTrackView(OnboardingTrack Track, IReadOnlyList<OnboardingUnitView> Units);

/// <summary>
/// The messaging onboarding state machine (Plan 4 Task 10, spec 7.7). Stateless; every method works on the caller's context (and joins its
/// transaction, or opens one), so the ops endpoints can add their <c>Ops:</c> audit row atomically and Tasks 12–13 can advance steps from
/// provisioning and webhooks.
/// <list type="bullet">
/// <item>Step rows are lazy: a missing row is <see cref="OnboardingStepStatus.NotStarted"/>.</item>
/// <item><see cref="OnboardingStepStatus.Done"/> needs every earlier step of the same track and unit Done
/// (<see cref="OnboardingWriteResult.OutOfOrder"/>); any other status may be set on any step. NotStarted is never set: it is the absence of
/// progress, not a transition. <c>SmsBrand/business-profile</c> Done also needs the unit's stored profile
/// (<see cref="OnboardingWriteResult.ProfileMissing"/>). The check and the write run in one transaction holding <c>UPDLOCK, HOLDLOCK</c> on the
/// unit's rows of the track (and the key range, so a concurrent lazy insert waits too): concurrent writes to one unit are serialised.</item>
/// <item>A rooftop is its own brand unit only once its <c>SmsBrand/business-profile</c> is Done (<see cref="IsOwnBrandUnit"/>); until then it
/// uses the group's. <see cref="RevertBrandUnitAsync"/> undoes a rooftop brand unit while its <c>brand</c> step is not Done.</item>
/// <item><c>ProviderRef</c>: null keeps the stored one (a provider id outlives status changes). <c>LastError</c>: replaced on every write (null
/// clears it), control characters flattened and truncated to 500; callers pass reason codes, never personal data or credential text.</item>
/// <item>The business profile's EIN, address and contact are encrypted together (purpose
/// <see cref="Purposes.MessagingOnboardingBusinessProfile"/>, AAD row id = the unit's <c>business-profile</c> step row) and read back only
/// through <see cref="ReadProfileAsync"/>, which writes <c>Read:BusinessProfile</c> first.</item>
/// </list>
/// </summary>
public sealed partial class OnboardingService(IFieldEncryptor encryptor)
{
    public const string ProfileEntityType = nameof(MessagingBusinessProfile);
    public const int MaxContactNameLength = 100;

    private static readonly JsonSerializerOptions PiiJson = new(JsonSerializerDefaults.Web);
    private readonly SensitiveFieldReader _reader = new(encryptor);

    /// <summary>Sets a step unconditionally (provisioning, webhooks, reconciler). See the overload with a precondition.</summary>
    public Task<OnboardingWriteResult> SetAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status,
        string? providerRef, string? lastError, string updatedBy, CancellationToken ct) =>
        SetAsync(db, tenantId, track, rooftopId, step, status, providerRef, lastError, updatedBy, null, ct);

    /// <summary>
    /// Sets one step of one unit: validates the step for the track and the rooftop for the track's unit kind (<see cref="OnboardingSteps.NeedsRooftop"/>;
    /// a rooftop outside the context's tenant is <see cref="OnboardingWriteResult.RooftopNotFound"/>), enforces the order for Done, then creates
    /// or updates the row. With a <paramref name="precondition"/>, see <see cref="OnboardingPrecondition"/>.
    /// </summary>
    public async Task<OnboardingWriteResult> SetAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status,
        string? providerRef, string? lastError, string updatedBy, OnboardingPrecondition? precondition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");

        var index = OnboardingSteps.IndexOf(track, step);
        if (index < 0)
            return new OnboardingWriteResult.Invalid("step", $"Must be one of: {string.Join(", ", OnboardingSteps.For(track))}.");
        if (!Enum.IsDefined(status) || status == OnboardingStepStatus.NotStarted)
            return new OnboardingWriteResult.Invalid("status", "Must be InProgress, WaitingOnProvider, ActionRequired, Done or Failed.");
        if (ValidateUnit(track, rooftopId) is { } unitError)
            return unitError;
        string? reference = null;
        if (providerRef is not null)
        {
            reference = providerRef.Trim();
            if (reference.Length == 0 || reference.Length > MessagingOnboarding.MaxProviderRefLength || reference.Any(char.IsControl))
                return new OnboardingWriteResult.Invalid("providerRef",
                    $"Must be 1 to {MessagingOnboarding.MaxProviderRefLength} characters, without control characters.");
        }
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new OnboardingWriteResult.RooftopNotFound();

        // Serialised per unit: the order check and the write see the same rows (an early return disposes, so rolls back, an own transaction).
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var unitRows = await LockUnitAsync(db, tenantId, track, rooftopId, ct);
        var row = unitRows.FirstOrDefault(o => o.Step == step);
        if (status == OnboardingStepStatus.Done)
        {
            var steps = OnboardingSteps.For(track);
            for (var i = 0; i < index; i++)
            {
                if (unitRows.FirstOrDefault(o => o.Step == steps[i]) is not { Status: OnboardingStepStatus.Done })
                    return new OnboardingWriteResult.OutOfOrder(steps[i]);
            }
            if (track == OnboardingTrack.SmsBrand && step == OnboardingSteps.BusinessProfile
                && (row is null || !await db.Set<MessagingBusinessProfile>().AnyAsync(p => p.OnboardingId == row.Id, ct)))
                return new OnboardingWriteResult.ProfileMissing();
        }

        if (CheckPrecondition(db, row, precondition) is { } failed)
            return failed;
        if (row is null)
        {
            row = new MessagingOnboarding { Id = Guid.NewGuid(), TenantId = tenantId, Track = track, RooftopId = rooftopId, Step = step };
            db.Add(row);
        }
        row.Status = status;
        if (reference is not null)
            row.ProviderRef = reference;
        row.LastError = CleanError(lastError);
        row.UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength);

        if (await SaveAsync(db, ct) is { } conflict)
            return conflict;
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Ok(row.Id, row.RowVersion);
    }

    /// <summary>
    /// Plan 4 Task 14: stores a brand unit's campaign throughput (<see cref="Campaigns.BrandThroughput.ConfigMember"/> in its
    /// <c>SmsBrand/campaign</c> step's ConfigJson, other members kept), as the reconciler (no precondition) or an operator (If-Match on the step
    /// row: 428 / 412) sets it. The status, ProviderRef and LastError are left alone. A unit with no campaign step row yet is
    /// <see cref="OnboardingWriteResult.OutOfOrder"/> (<c>campaign</c>): there is no campaign to pace. A rooftop outside the tenant is
    /// <see cref="OnboardingWriteResult.RooftopNotFound"/>; a value outside 1..6000 <see cref="OnboardingWriteResult.Invalid"/>. Storing the value
    /// already stored writes nothing. Serialised with the unit's other writes, as <c>SetAsync</c>.
    /// <para>
    /// Fix round 1 (M3): <paramref name="source"/> (<see cref="Campaigns.BrandThroughput.SourceOperator"/> or
    /// <see cref="Campaigns.BrandThroughput.SourceTwilio"/>) is stored as <c>throughputSource</c>. The operator's value wins: a Twilio-sourced
    /// write over an operator-set value writes nothing (still <see cref="OnboardingWriteResult.Ok"/>). An operator may replace either.
    /// </para>
    /// </summary>
    public async Task<OnboardingWriteResult> SetCampaignThroughputAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, int perMinute, string source, string updatedBy, OnboardingPrecondition? precondition,
        CancellationToken ct)
    {
        if (source is not (Campaigns.BrandThroughput.SourceOperator or Campaigns.BrandThroughput.SourceTwilio))
            throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown throughput source.");
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");
        if (perMinute is < Campaigns.BrandThroughput.Min or > Campaigns.BrandThroughput.Max)
            return new OnboardingWriteResult.Invalid("throughputPerMinute",
                $"Must be a whole number from {Campaigns.BrandThroughput.Min} to {Campaigns.BrandThroughput.Max}.");
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new OnboardingWriteResult.RooftopNotFound();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var unitRows = await LockUnitAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, ct);
        var row = unitRows.FirstOrDefault(o => o.Step == OnboardingSteps.Campaign);
        if (row is null)
            return new OnboardingWriteResult.OutOfOrder(OnboardingSteps.Campaign);
        if (CheckPrecondition(db, row, precondition) is { } failed)
            return failed;
        var stored = Campaigns.BrandThroughput.SourceOf(row.ConfigJson);
        var operatorKept = source != Campaigns.BrandThroughput.SourceOperator && stored == Campaigns.BrandThroughput.SourceOperator;
        if (!operatorKept && (Campaigns.BrandThroughput.Read(row.ConfigJson, out _) != perMinute || stored != source))
        {
            row.ConfigJson = Campaigns.BrandThroughput.With(row.ConfigJson, perMinute, source);
            row.UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength);
            if (await SaveAsync(db, ct) is { } conflict)
                return conflict;
        }
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Ok(row.Id, row.RowVersion);
    }

    /// <summary>
    /// Final fix wave (F6): rewrites a step's ConfigJson (<paramref name="config"/>: from the stored value to the new one) and LastError
    /// (<paramref name="lastError"/>: from the stored value to the new one, cleaned as <see cref="CleanError"/>), leaving the status and ProviderRef
    /// alone. A step with no row is <see cref="OnboardingWriteResult.OutOfOrder"/>. Unconditional (internal callers); serialised with the unit's
    /// other writes, in the caller's transaction or its own. Nothing changed writes nothing.
    /// </summary>
    public async Task<OnboardingWriteResult> SetStepConfigAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, Func<string?, string?> config,
        Func<string?, string?> lastError, string updatedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(lastError);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var row = (await LockUnitAsync(db, tenantId, track, rooftopId, ct)).FirstOrDefault(o => o.Step == step);
        if (row is null)
            return new OnboardingWriteResult.OutOfOrder(step);
        var json = config(row.ConfigJson);
        var error = CleanError(lastError(row.LastError));
        if (json != row.ConfigJson || error != row.LastError)
        {
            row.ConfigJson = json;
            row.LastError = error;
            row.UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength);
            if (await SaveAsync(db, ct) is { } conflict)
                return conflict;
        }
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Ok(row.Id, row.RowVersion);
    }

    /// <summary>
    /// Plan 5 Task 8: the marker a step's ConfigJson carries when the step was adopted from a dealer's own Twilio account rather than provisioned
    /// (<see cref="MarkAdoptedAsync"/>). Written exactly as <c>"adopted":true</c> (the reconciler finds adopted units by it).
    /// </summary>
    public const string AdoptedMarker = "\"adopted\":true";

    /// <summary>The steps of <see cref="OnboardingTrack.SmsBrand"/> an adoption marks Done (<c>carrier-optout</c> stays the operator's).</summary>
    public static readonly IReadOnlyList<string> AdoptedSteps =
        [OnboardingSteps.BusinessProfile, OnboardingSteps.Brand, OnboardingSteps.Campaign, OnboardingSteps.MessagingService];

    /// <summary>Whether a step's ConfigJson carries the adoption marker.</summary>
    public static bool IsAdopted(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("adopted", out var v)
                   && v.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string WithAdopted(string? configJson)
    {
        System.Text.Json.Nodes.JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(configJson) ? new System.Text.Json.Nodes.JsonObject()
                : System.Text.Json.Nodes.JsonNode.Parse(configJson) as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        }
        catch (JsonException)
        {
            root = new System.Text.Json.Nodes.JsonObject();
        }
        root["adopted"] = true;
        return root.ToJsonString();
    }

    /// <summary>
    /// Plan 5 Task 8: marks a brand unit's <see cref="AdoptedSteps"/> Done in one write (the unit's rows locked as in <c>SetAsync</c>; the caller's
    /// transaction or its own): each with the adoption marker in its ConfigJson, LastError cleared, and the ProviderRef from
    /// <paramref name="providerRefs"/> when given (null keeps the stored one). This is the only way those steps become Done without a provisioning
    /// action: the dealer's own account already holds what they stand for, so <c>business-profile</c> needs no stored profile here (the brand
    /// was registered by the dealer). Only <see cref="Messaging.Twilio.TwilioAdoption"/> calls it. Returns the <c>messaging-service</c> row.
    /// </summary>
    public Task<OnboardingWriteResult> MarkAdoptedAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, IReadOnlyDictionary<string, string?> providerRefs, string updatedBy, CancellationToken ct) =>
        MarkAdoptedAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, AdoptedSteps, providerRefs, updatedBy, ct);

    /// <summary>
    /// Plan 5 Task 9: the steps of <see cref="OnboardingTrack.EmailGroup"/> connecting a dealer's own SendGrid account marks Done
    /// (<see cref="Messaging.SendGrid.SendGridAdoption"/>): <c>subuser</c> (the dealer's account stands in for the platform subuser) and
    /// <c>subdomain</c> (its signed event webhook is configured; no shared-domain sender exists in this mode). <c>test-send</c> and <c>live</c>
    /// stay as for any group.
    /// </summary>
    public static readonly IReadOnlyList<string> AdoptedEmailSteps = [OnboardingSteps.Subuser, OnboardingSteps.Subdomain];

    /// <summary>
    /// As <see cref="MarkAdoptedAsync(PlatformDbContext, Guid, Guid?, IReadOnlyDictionary{string, string?}, string, CancellationToken)"/> for
    /// <paramref name="steps"/> of <paramref name="track"/>, which must be the track's first steps in order (so no Done step follows one that is
    /// not). Only the adoption services call it; returns the last step's row.
    /// </summary>
    public async Task<OnboardingWriteResult> MarkAdoptedAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, IReadOnlyList<string> steps, IReadOnlyDictionary<string, string?> providerRefs,
        string updatedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0 || !steps.SequenceEqual(OnboardingSteps.For(track).Take(steps.Count)))
            throw new ArgumentException("The adopted steps must be the track's first steps, in order.", nameof(steps));
        if (ValidateUnit(track, rooftopId) is { } unitError)
            return unitError;
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(providerRefs);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new OnboardingWriteResult.RooftopNotFound();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var unitRows = await LockUnitAsync(db, tenantId, track, rooftopId, ct);
        MessagingOnboarding? last = null;
        foreach (var step in steps)
        {
            var row = unitRows.FirstOrDefault(o => o.Step == step);
            if (row is null)
            {
                row = new MessagingOnboarding { Id = Guid.NewGuid(), TenantId = tenantId, Track = track, RooftopId = rooftopId, Step = step };
                db.Add(row);
            }
            row.Status = OnboardingStepStatus.Done;
            if (providerRefs.GetValueOrDefault(step) is { } reference)
            {
                reference = reference.Trim();
                if (reference.Length == 0 || reference.Length > MessagingOnboarding.MaxProviderRefLength || reference.Any(char.IsControl))
                    return new OnboardingWriteResult.Invalid("providerRef", "Not a provider id.");
                row.ProviderRef = reference;
            }
            row.LastError = null;
            row.ConfigJson = WithAdopted(row.ConfigJson);
            row.UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength);
            last = row;
        }
        if (await SaveAsync(db, ct) is { } conflict)
            return conflict;
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Ok(last!.Id, last.RowVersion);
    }

    /// <summary>
    /// The unit's rows of the track, read <c>WITH (UPDLOCK, HOLDLOCK)</c> and tracked: until the transaction ends no other writer can change them or
    /// insert a step into the unit (HOLDLOCK takes the key range of the unique index's (TenantId, Track, RooftopId) prefix). Needs a transaction.
    /// </summary>
    private static Task<List<MessagingOnboarding>> LockUnitAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, CancellationToken ct)
    {
        var name = track.ToString();
        var rows = rooftopId is { } r
            ? db.Set<MessagingOnboarding>().FromSql(
                $"SELECT * FROM integration.MessagingOnboarding WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = {tenantId} AND Track = {name} AND RooftopId = {r}")
            : db.Set<MessagingOnboarding>().FromSql(
                $"SELECT * FROM integration.MessagingOnboarding WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = {tenantId} AND Track = {name} AND RooftopId IS NULL");
        return rows.ToListAsync(ct);
    }

    /// <summary>
    /// Whether a rooftop is its own brand unit (a separate EIN): its <c>SmsBrand/business-profile</c> step is Done. Until then it uses the group's
    /// brand unit, whatever other SmsBrand rows it has.
    /// </summary>
    public static bool IsOwnBrandUnit(IEnumerable<MessagingOnboarding> rooftopSmsBrandRows) =>
        rooftopSmsBrandRows.Any(o => o.Track == OnboardingTrack.SmsBrand && o.Step == OnboardingSteps.BusinessProfile && o.Status == OnboardingStepStatus.Done);

    /// <summary>
    /// Undoes a rooftop brand unit: deletes the rooftop's SmsBrand step rows and its business profile, so the rooftop is back on the group's brand
    /// unit. Refused (<see cref="OnboardingWriteResult.BrandRegistered"/>) once its <c>brand</c> step is Done: a registered brand is the provider's
    /// record, not ours to forget. Nothing to delete is still <see cref="OnboardingWriteResult.Reverted"/> (with no steps). Runs in the caller's
    /// transaction or its own, with the unit's rows locked as in <see cref="SetAsync(PlatformDbContext, Guid, OnboardingTrack, Guid?, string, OnboardingStepStatus, string?, string?, string, OnboardingPrecondition?, CancellationToken)"/>.
    /// </summary>
    public Task<OnboardingWriteResult> RevertBrandUnitAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, CancellationToken ct) =>
        RevertBrandUnitAsync(db, tenantId, rooftopId, null, ct);

    /// <summary>Reason code of <see cref="OnboardingWriteResult.BrandSubmitted"/>: a step of the unit names a provider object.</summary>
    public const string RevertProviderObjects = "provider-objects-exist";

    /// <summary>Reason code of <see cref="OnboardingWriteResult.BrandSubmitted"/>: the unit's brand registration is under way.</summary>
    public const string RevertBrandInProgress = "brand-in-progress";

    /// <summary>
    /// As <see cref="RevertBrandUnitAsync(PlatformDbContext, Guid, Guid, CancellationToken)"/>, with an optional If-Match check (Plan 4 Task 12,
    /// carried requirement 4) against the unit's anchor row: its <c>business-profile</c> step row, else its first step row in track order. A unit
    /// with no rows must not be named (412); one with rows needs the version (428). Also refused (<see cref="OnboardingWriteResult.BrandSubmitted"/>)
    /// while any of its rows has a ProviderRef or its <c>brand</c> step is InProgress or WaitingOnProvider: reverting would orphan provider objects.
    /// Fix round 1 (I1): also while a row is InProgress with <c>provider-outcome-unknown</c>, or the rooftop has a non-Disabled Twilio SMS
    /// connection (disable it first: the rooftop's sending moved to it).
    /// </summary>
    public async Task<OnboardingWriteResult> RevertBrandUnitAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, OnboardingPrecondition? precondition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");
        if (rooftopId == Guid.Empty || !await db.Set<Rooftop>().AnyAsync(x => x.Id == rooftopId, ct))
            return new OnboardingWriteResult.RooftopNotFound();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var rows = await LockUnitAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, ct);
        if (rows.Any(o => o.Step == OnboardingSteps.Brand && o.Status == OnboardingStepStatus.Done))
            return new OnboardingWriteResult.BrandRegistered();
        if (rows.Any(o => o.Step == OnboardingSteps.Brand && o.Status is OnboardingStepStatus.InProgress or OnboardingStepStatus.WaitingOnProvider))
            return new OnboardingWriteResult.BrandSubmitted(RevertBrandInProgress);
        if (rows.Any(o => !string.IsNullOrEmpty(o.ProviderRef)))
            return new OnboardingWriteResult.BrandSubmitted(RevertProviderObjects);
        // Fix round 1 (I1): a create whose outcome is unknown may have made a real object at Twilio; and a rooftop Twilio connection (its own
        // subaccount, or its connection on the group's) moves the rooftop's sending off the group's, which a revert would leave stranded.
        if (rows.Any(o => o.Status == OnboardingStepStatus.InProgress && o.LastError == Messaging.Twilio.TwilioProvisioning.OutcomeUnknown)
            || await db.Set<ProviderConnection>().AnyAsync(c => c.RooftopId == rooftopId && c.Provider == ProviderKind.Twilio
                                                             && c.Channel == ProviderChannel.Sms && c.Status != ProviderConnectionStatus.Disabled, ct))
            return new OnboardingWriteResult.BrandSubmitted(RevertProviderObjects);
        var anchor = rows.OrderBy(o => OnboardingSteps.IndexOf(OnboardingTrack.SmsBrand, o.Step)).FirstOrDefault();
        if (CheckPrecondition(db, anchor, precondition) is { } failed)
            return failed;
        if (rows.Count == 0)
            return new OnboardingWriteResult.Reverted([], false);

        var ids = rows.Select(o => o.Id).ToList();
        var profiles = await db.Set<MessagingBusinessProfile>().Where(p => ids.Contains(p.OnboardingId)).ToListAsync(ct);
        // Profiles first (they reference the step rows), in their own save.
        db.RemoveRange(profiles);
        await db.SaveChangesAsync(ct);
        db.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Reverted(rows.Select(o => o.Step).OrderBy(o => OnboardingSteps.IndexOf(OnboardingTrack.SmsBrand, o)).ToList(),
            profiles.Count > 0);
    }

    /// <summary>The track's rule for the unit's rooftop, or null when it holds.</summary>
    private static OnboardingWriteResult.Invalid? ValidateUnit(OnboardingTrack track, Guid? rooftopId) => OnboardingSteps.NeedsRooftop(track) switch
    {
        true when rooftopId is null => new("rooftopId", $"Required for the {track} track."),
        false when rooftopId is not null => new("rooftopId", $"The {track} track is the dealer group's; leave rooftopId out."),
        _ when rooftopId == Guid.Empty => new("rooftopId", "Must not be the empty id."),
        _ => null,
    };

    /// <summary>
    /// A provider error code or short reason fit for <c>LastError</c>: control characters become spaces, then trimmed and truncated to
    /// <see cref="MessagingOnboarding.MaxLastErrorLength"/>; blank is null. It cannot recognise personal data: callers pass codes.
    /// </summary>
    public static string? CleanError(string? error)
    {
        if (error is null)
            return null;
        var flat = new string(error.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return flat.Length == 0 ? null : Truncate(flat, MessagingOnboarding.MaxLastErrorLength).TrimEnd();
    }

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;

    private static OnboardingWriteResult? CheckPrecondition<T>(PlatformDbContext db, T? row, OnboardingPrecondition? precondition) where T : Data.Common.Entity
    {
        if (precondition is null)
            return null;
        if (row is null)
            return precondition.IfMatch is null ? null : new OnboardingWriteResult.PreconditionFailed();
        if (precondition.IfMatch is null)
            return new OnboardingWriteResult.PreconditionRequired();
        if (!row.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
            return new OnboardingWriteResult.PreconditionFailed();
        db.Entry(row).Property(x => x.RowVersion).OriginalValue = precondition.IfMatch;
        return null;
    }

    /// <summary>Saves; a lost race (concurrent update, or a concurrent lazy create of the same step) is <see cref="OnboardingWriteResult.PreconditionFailed"/>.</summary>
    private static async Task<OnboardingWriteResult?> SaveAsync(PlatformDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return new OnboardingWriteResult.PreconditionFailed();
        }
        catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
        {
            db.ChangeTracker.Clear();
            return new OnboardingWriteResult.PreconditionFailed();
        }
    }

    /// <summary>
    /// Every track with its units and steps, for the ops console: the group's <see cref="OnboardingTrack.SmsBrand"/> unit and every separate-EIN
    /// rooftop's; one <see cref="OnboardingTrack.SmsRooftop"/> unit per rooftop of the tenant; the <see cref="OnboardingTrack.EmailGroup"/> unit;
    /// an <see cref="OnboardingTrack.EmailRooftopDomain"/> unit per rooftop that has started one. <c>business-profile</c> steps say whether a
    /// profile is stored (and its version, for If-Match), never what it holds.
    /// </summary>
    public async Task<IReadOnlyList<OnboardingTrackView>> GetOverviewAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking().ToListAsync(ct);
        var profiles = await db.Set<MessagingBusinessProfile>().AsNoTracking()
            .Select(p => new { p.OnboardingId, p.RowVersion })
            .ToDictionaryAsync(p => p.OnboardingId, p => p.RowVersion, ct);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => x.Id).ToListAsync(ct);

        IEnumerable<Guid?> UnitsWithRows(OnboardingTrack track) =>
            rooftops.Where(id => rows.Any(o => o.Track == track && o.RooftopId == id)).Select(id => (Guid?)id);

        OnboardingUnitView Unit(OnboardingTrack track, Guid? rooftopId)
        {
            var steps = OnboardingSteps.For(track).Select(step =>
            {
                var row = rows.FirstOrDefault(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
                bool? hasProfile = null;
                byte[]? profileVersion = null;
                if (track == OnboardingTrack.SmsBrand && step == OnboardingSteps.BusinessProfile)
                {
                    hasProfile = row is not null && profiles.TryGetValue(row.Id, out profileVersion);
                }
                return row is null
                    ? new OnboardingStepView(step, OnboardingStepStatus.NotStarted, null, null, null, null, null, null, hasProfile, null)
                    : new OnboardingStepView(step, row.Status, row.Id, row.ProviderRef, row.LastError, row.UpdatedAt, row.UpdatedByName, row.RowVersion,
                        hasProfile, profileVersion,
                        // Plan 4 Task 14: the campaign's stored throughput (null when unset or unusable; pacing then uses 60).
                        track == OnboardingTrack.SmsBrand && step == OnboardingSteps.Campaign ? Campaigns.BrandThroughput.Read(row.ConfigJson, out _) : null,
                        // Plan 5 Task 8: adopted from the dealer's own account rather than provisioned.
                        IsAdopted(row.ConfigJson));
            }).ToList();
            return new OnboardingUnitView(rooftopId, steps);
        }

        return
        [
            new(OnboardingTrack.SmsBrand, [Unit(OnboardingTrack.SmsBrand, null), .. UnitsWithRows(OnboardingTrack.SmsBrand).Select(r => Unit(OnboardingTrack.SmsBrand, r))]),
            new(OnboardingTrack.SmsRooftop, rooftops.Select(r => Unit(OnboardingTrack.SmsRooftop, r)).ToList()),
            new(OnboardingTrack.EmailGroup, [Unit(OnboardingTrack.EmailGroup, null)]),
            new(OnboardingTrack.EmailRooftopDomain, UnitsWithRows(OnboardingTrack.EmailRooftopDomain).Select(r => Unit(OnboardingTrack.EmailRooftopDomain, r)).ToList()),
            new(OnboardingTrack.EmailGroupDomain, [Unit(OnboardingTrack.EmailGroupDomain, null)]),
        ];
    }

    [GeneratedRegex(@"^(?:[0-9]{2}-[0-9]{7}|[0-9]{9})$", RegexOptions.CultureInvariant)]
    private static partial Regex EinPattern();

    [GeneratedRegex(@"^[0-9]{5}(?:-[0-9]{4})?$", RegexOptions.CultureInvariant)]
    private static partial Regex PostalCodePattern();

    /// <summary>
    /// Checks and normalises a business profile. Errors are keyed by JSON path and never contain the value. Legal name, street and city: required,
    /// at most 200; contact names: required, at most <see cref="MaxContactNameLength"/>; none with control characters. EIN: <c>NN-NNNNNNN</c> or 9
    /// digits, stored as 9 digits. State: a USPS code (<see cref="SensitiveDataService.UsStateCodes"/>), any case. Postal code: ZIP or ZIP+4. Email:
    /// one address with a dotted domain, lower-cased (<see cref="ContactPoints.NormalizeEmail"/>). Phone: E.164 (<see cref="ContactPoints.NormalizePhone"/>).
    /// Website (optional): an absolute http(s) URL of at most 200 characters.
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Errors, BusinessProfile? Profile) ValidateProfile(BusinessProfileInput? input)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            errors[""] = "Required.";
            return (errors, null);
        }

        string Text(string field, string? value, int max)
        {
            var trimmed = value?.Trim() ?? "";
            if (trimmed.Length == 0)
                errors[field] = "Required.";
            else if (trimmed.Length > max || trimmed.Any(char.IsControl))
                errors[field] = $"At most {max} characters, without control characters.";
            return trimmed;
        }

        var legalName = Text("legalName", input.LegalName, MessagingBusinessProfile.MaxLegalNameLength);

        var einRaw = input.Ein?.Trim() ?? "";
        var ein = EinPattern().IsMatch(einRaw) ? einRaw.Replace("-", "", StringComparison.Ordinal) : "";
        if (ein.Length == 0)
            errors["ein"] = "Must be NN-NNNNNNN or 9 digits.";

        if (input.Address is null)
            errors["address"] = "Required.";
        var street = Text("address.street", input.Address?.Street, MessagingBusinessProfile.MaxStreetLength);
        var city = Text("address.city", input.Address?.City, MessagingBusinessProfile.MaxCityLength);
        var state = input.Address?.State?.Trim().ToUpperInvariant() ?? "";
        if (!SensitiveDataService.UsStateCodes.Contains(state))
            errors["address.state"] = "Must be a 2-letter US state code.";
        var postalCode = input.Address?.PostalCode?.Trim() ?? "";
        if (!PostalCodePattern().IsMatch(postalCode))
            errors["address.postalCode"] = "Must be a ZIP code (NNNNN or NNNNN-NNNN).";

        if (input.Contact is null)
            errors["contact"] = "Required.";
        var firstName = Text("contact.firstName", input.Contact?.FirstName, MaxContactNameLength);
        var lastName = Text("contact.lastName", input.Contact?.LastName, MaxContactNameLength);
        var email = ValidEmail(input.Contact?.Email);
        if (email is null)
            errors["contact.email"] = "Must be a valid email address.";
        var phone = string.IsNullOrWhiteSpace(input.Contact?.Phone) ? null : ContactPoints.NormalizePhone(input.Contact.Phone);
        if (phone is null)
            errors["contact.phone"] = "Must be a valid phone number.";

        string? website = null;
        if (!string.IsNullOrWhiteSpace(input.Website))
        {
            website = input.Website.Trim();
            if (website.Length > MessagingBusinessProfile.MaxWebsiteLength
                || !Uri.TryCreate(website, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || !uri.Host.Contains('.', StringComparison.Ordinal))
                errors["website"] = $"Must be an http(s) URL of at most {MessagingBusinessProfile.MaxWebsiteLength} characters.";
        }

        return errors.Count > 0
            ? (errors, null)
            : (errors, new BusinessProfile(legalName, ein, street, city, state, postalCode, firstName, lastName, email!, phone!, website));
    }

    private static string? ValidEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || ContactPoints.NormalizeEmail(raw) is not { } email)
            return null;
        if (email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return null;
        var domain = address.Host;
        return domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('.') && !domain.EndsWith('.') ? email : null;
    }

    /// <summary>
    /// Creates or replaces the brand unit's business profile (null <paramref name="rooftopId"/> is the group; a rooftop id makes that rooftop a
    /// separate-EIN brand unit). Creates the unit's <c>business-profile</c> step row (NotStarted) when it has none, without changing an existing
    /// step's status. With a <paramref name="precondition"/>, the profile row is the one checked. Encrypts the EIN, address and contact under the step
    /// row's id; only the legal name and website are plain.
    /// </summary>
    public async Task<OnboardingWriteResult> PutProfileAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, BusinessProfileInput? input, string updatedBy, OnboardingPrecondition? precondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");

        var (errors, profile) = ValidateProfile(input);
        if (profile is null)
        {
            var (field, message) = errors.OrderBy(e => e.Key, StringComparer.Ordinal).First();
            return new OnboardingWriteResult.Invalid(field, message);
        }
        if (ValidateUnit(OnboardingTrack.SmsBrand, rooftopId) is { } unitError)
            return unitError;
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new OnboardingWriteResult.RooftopNotFound();

        // Locked like a step write, so a concurrent revert or business-profile Done sees either the old or the new profile.
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var step = (await LockUnitAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, ct)).SingleOrDefault(o => o.Step == OnboardingSteps.BusinessProfile);
        // Fix round 2 (M5): the profile submitted for review and the stored one must not differ (covers the PUT and the provisioning action).
        if (step is { Status: OnboardingStepStatus.WaitingOnProvider })
            return new OnboardingWriteResult.ProfileInReview();
        var row = step is null ? null : await db.Set<MessagingBusinessProfile>().SingleOrDefaultAsync(p => p.OnboardingId == step.Id, ct);
        if (CheckPrecondition(db, row, precondition) is { } failed)
            return failed;

        if (step is null)
        {
            step = new MessagingOnboarding
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Track = OnboardingTrack.SmsBrand, RooftopId = rooftopId, Step = OnboardingSteps.BusinessProfile,
                Status = OnboardingStepStatus.NotStarted, UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength),
            };
            db.Add(step);
        }
        if (row is null)
        {
            row = new MessagingBusinessProfile { Id = Guid.NewGuid(), TenantId = tenantId, OnboardingId = step.Id };
            db.Add(row);
        }

        var pii = JsonSerializer.Serialize(new ProfilePii(profile.Ein, profile.ContactFirstName, profile.ContactLastName, profile.ContactEmail,
            profile.ContactPhone, profile.Street, profile.City, profile.State, profile.PostalCode), PiiJson);
        var encrypted = await encryptor.EncryptAsync(tenantId, Purposes.MessagingOnboardingBusinessProfile, step.Id, pii, ct);
        row.LegalName = profile.LegalName;
        row.Website = profile.Website;
        // Plan 4 Task 12 (carried requirement 6): who last stored the profile is the step's UpdatedByName, on a replacement too.
        step.UpdatedByName = Truncate(updatedBy.Trim(), MessagingOnboarding.MaxUpdatedByNameLength);
        row.PiiEncrypted = encrypted.Ciphertext;
        row.EncryptionKeyId = encrypted.KeyId;

        // The step row (when new) and the profile go in one save.
        if (await SaveAsync(db, ct) is { } conflict)
            return conflict;
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new OnboardingWriteResult.Ok(row.Id, row.RowVersion);
    }

    /// <summary>
    /// The brand unit's decrypted business profile, or null when it has none (or, fix round 1, when its document lacks the address). Writes the <c>Read:BusinessProfile</c> audit row (entity
    /// <see cref="MessagingBusinessProfile"/>, the profile row's id) before returning; a tampered or copied blob throws
    /// <see cref="System.Security.Cryptography.CryptographicException"/> and audits nothing.
    /// </summary>
    public async Task<BusinessProfile?> ReadProfileAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the onboarding tenant.");

        var row = await (
                from o in db.Set<MessagingOnboarding>()
                join p in db.Set<MessagingBusinessProfile>() on o.Id equals p.OnboardingId
                where o.TenantId == tenantId && o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId && o.Step == OnboardingSteps.BusinessProfile
                select p)
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is null)
            return null;

        var json = await _reader.ReadAsync(db, ProfileEntityType, row.Id, Purposes.MessagingOnboardingBusinessProfile, row.OnboardingId,
            new EncryptedValue(row.PiiEncrypted, row.EncryptionKeyId), ct);
        var pii = JsonSerializer.Deserialize<ProfilePii>(json, PiiJson)
            ?? throw new InvalidOperationException("The business profile's encrypted document is empty.");
        // Fix round 1 (M1): a document without the address (stored before the address was encrypted) is no usable profile: null, so callers
        // answer onboarding-profile-missing instead of sending blank fields to the provider.
        if (string.IsNullOrWhiteSpace(pii.Street) || string.IsNullOrWhiteSpace(pii.City) || string.IsNullOrWhiteSpace(pii.State)
            || string.IsNullOrWhiteSpace(pii.PostalCode))
            return null;
        return new BusinessProfile(row.LegalName, pii.Ein, pii.Street, pii.City, pii.State, pii.PostalCode, pii.ContactFirstName,
            pii.ContactLastName, pii.ContactEmail, pii.ContactPhone, row.Website);
    }

    /// <summary>The encrypted part of a business profile: the EIN, the contact and (Plan 4 Task 12) the address.</summary>
    private sealed record ProfilePii(
        string Ein, string ContactFirstName, string ContactLastName, string ContactEmail, string ContactPhone, string? Street, string? City,
        string? State, string? PostalCode);
}
