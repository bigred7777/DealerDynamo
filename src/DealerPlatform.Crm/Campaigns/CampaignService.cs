using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>How a campaign change ended (Plan 3 Task 16); the endpoints map each to its HTTP answer.</summary>
public enum CampaignOutcome
{
    Ok,
    /// <summary>No such campaign, or a rooftop outside the caller's scope (404, see <see cref="CampaignResult.NotFoundTitle"/>).</summary>
    NotFound,
    /// <summary>A field or the segment definition is invalid (400, see <see cref="CampaignResult.Errors"/>).</summary>
    Invalid,
    /// <summary>Not allowed in the campaign's status (409 <c>invalid-status</c>).</summary>
    InvalidStatus,
    /// <summary>The <c>If-Match</c> version is no longer current (412).</summary>
    Stale,
}

/// <param name="Outcome">How it ended.</param>
/// <param name="Errors">Field errors for <see cref="CampaignOutcome.Invalid"/>.</param>
/// <param name="Id">The campaign (create).</param>
/// <param name="RowVersion">The row's new version after <see cref="CampaignOutcome.Ok"/> (the ETag to answer with).</param>
/// <param name="NotFoundTitle">What was not found.</param>
public sealed record CampaignResult(
    CampaignOutcome Outcome, IReadOnlyDictionary<string, string>? Errors = null, Guid? Id = null, byte[]? RowVersion = null, string? NotFoundTitle = null)
{
    public static CampaignResult Of(CampaignOutcome outcome) => new(outcome);

    public static CampaignResult NotFound(string title = "The campaign was not found.") => new(CampaignOutcome.NotFound, NotFoundTitle: title);

    public static CampaignResult Invalid(IReadOnlyDictionary<string, string> errors) => new(CampaignOutcome.Invalid, errors);

    public static CampaignResult Invalid(string field, string error) => Invalid(new Dictionary<string, string>(StringComparer.Ordinal) { [field] = error });
}

/// <summary>A new campaign, shape-parsed by the endpoint.</summary>
public sealed record NewCampaign(string? Name, CampaignType Type, Guid RooftopId, Guid? SegmentId, JsonElement? SegmentDefinition, Guid? MessageTemplateId);

/// <summary>A PATCH: each null field is left as it is. Giving <see cref="SegmentId"/> clears the inline definition and the other way round.</summary>
public sealed record CampaignChanges(string? Name, CampaignType? Type, Guid? RooftopId, Guid? SegmentId, JsonElement? SegmentDefinition, Guid? MessageTemplateId);

/// <summary>One customer of a preview sample.</summary>
public sealed record PreviewCustomer(Guid Id, string Name);

/// <summary>A preview: how many customers the segment matches now, and the first <see cref="CampaignService.SampleSize"/> of them.</summary>
public sealed record CampaignPreview(int Count, IReadOnlyList<PreviewCustomer> Sample);

/// <summary>
/// Campaigns (Plan 3 Task 16). Scoped: works on the request's <see cref="PlatformDbContext"/>; callers have checked <c>campaign.manage</c>
/// and pass the rooftops where the caller holds it (a campaign or rooftop elsewhere is 404). Writes only <c>crm.*</c> and the scheduled job;
/// logs ids only.
/// <list type="bullet">
/// <item><b>Fields.</b> Name (required, at most <see cref="MaxNameLength"/>), type, rooftop, a saved segment <i>or</i> an inline definition
/// (both is 400; an inline definition must compile, <see cref="SegmentCompiler"/>), and the message template (it must exist, be SMS or
/// email, and be tenant-wide or this rooftop's; its channel is the campaign's). A draft may lack the segment and the template.</item>
/// <item><b>Lifecycle (ruling 5).</b> Edits (PATCH) in Draft or Scheduled only (a Scheduled email campaign's edit runs the schedule-time
/// email checks again); schedule from Draft or Scheduled (again = reschedule; a
/// past time means now; needs exactly one segment that compiles and a template, else 400; an email template also needs unsubscribe
/// links to be issuable, the rooftop's postal address and room for the footer, see <c>EmailErrorsAsync</c>); cancel from Scheduled or Sending (the job is
/// cancelled; a run already claimed stops at its guard); delete (soft) in Draft, Sent or Cancelled. Anything else is 409
/// <c>invalid-status</c>. Every change needs the current row version (412) and locks the campaign row (UPDLOCK), so it serialises with a
/// running batch.</item>
/// <item><b>Audience (user decision U8).</b> The segment, limited to the scheduling user's own stores (<see cref="AudienceScope"/>):
/// stored on schedule, recomputed on every reschedule and on every edit while Scheduled, applied by the send job; the preview applies
/// the caller's scope. The rooftop decides the sender, the footer address and the quiet-hours rooftop zone.</item>
/// </list>
/// </summary>
public sealed partial class CampaignService(
    PlatformDbContext db, IJobScheduler jobs, ITenantSettingsCache settings, UnsubscribeTokens tokens, TimeProvider time, ILogger<CampaignService> logger)
{
    public const string Permission = "campaign.manage";
    public const int MaxNameLength = 100;
    public const int SampleSize = 20;

    public async Task<CampaignResult> CreateAsync(NewCampaign input, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Campaigns need a tenant context.");
        if (!allowedRooftops.Contains(input.RooftopId))
            return CampaignResult.NotFound("The rooftop was not found.");
        var definition = Present(input.SegmentDefinition);
        var errors = await ValidateAsync(input.Name, input.RooftopId, input.SegmentId, definition, input.MessageTemplateId, ct);
        if (errors.Count > 0)
            return CampaignResult.Invalid(errors);

        var campaign = new Campaign
        {
            TenantId = tenantId, RooftopId = input.RooftopId, Name = input.Name!.Trim(), Type = input.Type, Status = CampaignStatus.Draft,
            SegmentId = input.SegmentId, SegmentDefinitionJson = definition?.GetRawText(), MessageTemplateId = input.MessageTemplateId,
        };
        db.Add(campaign);
        await db.SaveChangesAsync(ct);
        LogChanged(logger, campaign.Id, "created");
        return new CampaignResult(CampaignOutcome.Ok, Id: campaign.Id, RowVersion: campaign.RowVersion);
    }

    public Task<CampaignResult> UpdateAsync(Guid id, byte[] rowVersion, CampaignChanges changes, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.RooftopId is { } rooftop && !allowedRooftops.Contains(rooftop))
            return Task.FromResult(CampaignResult.NotFound("The rooftop was not found."));
        return ChangeAsync(id, rowVersion, allowedRooftops, "updated", async (campaign, token) =>
        {
            if (campaign.Status is not (CampaignStatus.Draft or CampaignStatus.Scheduled))
                return CampaignResult.Of(CampaignOutcome.InvalidStatus);
            var definition = Present(changes.SegmentDefinition);
            if (changes.SegmentId is not null && definition is not null)
                return CampaignResult.Invalid("segmentDefinition", "Give segmentId or segmentDefinition, not both.");

            var name = changes.Name ?? campaign.Name;
            var rooftopId = changes.RooftopId ?? campaign.RooftopId;
            var segmentId = definition is not null ? null : changes.SegmentId ?? campaign.SegmentId;
            var definitionJson = changes.SegmentId is not null ? null : definition?.GetRawText() ?? campaign.SegmentDefinitionJson;
            var templateId = changes.MessageTemplateId ?? campaign.MessageTemplateId;
            // Only what changed is re-validated against the database, except the template, whose rooftop must fit a new rooftop too.
            var errors = await ValidateAsync(name, rooftopId, changes.SegmentId, definition, templateId, token);
            if (errors.Count > 0)
                return CampaignResult.Invalid(errors);

            campaign.Name = name.Trim();
            campaign.Type = changes.Type ?? campaign.Type;
            campaign.RooftopId = rooftopId;
            campaign.SegmentId = segmentId;
            campaign.SegmentDefinitionJson = definitionJson;
            campaign.MessageTemplateId = templateId;
            // U8: an edit while Scheduled recomputes the audience scope from the editor's current permissions.
            if (campaign.Status == CampaignStatus.Scheduled)
                (await ScopeAsync(campaign.TenantId, allowedRooftops, token)).StoreOn(campaign, db.Tenant.UserId);

            // Fix round 2: a Scheduled campaign is checked again as scheduling checks it (postal address, signing key, footer room), so
            // an edit cannot slip past them. A Draft is checked when it is scheduled.
            if (campaign.Status == CampaignStatus.Scheduled && campaign.MessageTemplateId is not null)
            {
                var emailErrors = new Dictionary<string, string>(StringComparer.Ordinal);
                await EmailErrorsAsync(campaign, emailErrors, token);
                if (emailErrors.Count > 0)
                    return CampaignResult.Invalid(emailErrors);
            }

            return null;
        }, ct);
    }

    public Task<CampaignResult> ScheduleAsync(Guid id, byte[] rowVersion, DateTime scheduledAt, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ChangeAsync(id, rowVersion, allowedRooftops, "scheduled", async (campaign, token) =>
        {
            if (campaign.Status is not (CampaignStatus.Draft or CampaignStatus.Scheduled))
                return CampaignResult.Of(CampaignOutcome.InvalidStatus);
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (await DefinitionErrorAsync(campaign, token) is { } segmentError)
                errors[segmentError.Field] = segmentError.Error;
            if (campaign.MessageTemplateId is null)
                errors["messageTemplateId"] = "Required to schedule.";
            else if (await TemplateErrorAsync(campaign.MessageTemplateId.Value, campaign.RooftopId, token) is { } templateError)
                errors["messageTemplateId"] = templateError;
            else
                await EmailErrorsAsync(campaign, errors, token);
            if (errors.Count > 0)
                return CampaignResult.Invalid(errors);

            var now = time.GetUtcNow().UtcDateTime;
            var at = ToUtc(scheduledAt);
            var due = at < now ? now : at;
            campaign.Status = CampaignStatus.Scheduled;
            campaign.ScheduledAt = due;
            // U8: the audience is the scheduling user's own stores, recomputed on every (re)schedule so a revoked permission narrows it.
            (await ScopeAsync(campaign.TenantId, allowedRooftops, token)).StoreOn(campaign, db.Tenant.UserId);
            await jobs.ScheduleAsync(CrmEvents.CampaignSendJob, campaign.Id, due, token);
            return null;
        }, ct);

    public Task<CampaignResult> CancelAsync(Guid id, byte[] rowVersion, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ChangeAsync(id, rowVersion, allowedRooftops, "cancelled", async (campaign, token) =>
        {
            if (campaign.Status is not (CampaignStatus.Scheduled or CampaignStatus.Sending))
                return CampaignResult.Of(CampaignOutcome.InvalidStatus);
            campaign.Status = CampaignStatus.Cancelled;
            campaign.GateBlockedSince = null;
            campaign.GateBlockedReason = null;
            await jobs.CancelAsync(CrmEvents.CampaignSendJob, campaign.Id, token);
            return null;
        }, ct);

    public Task<CampaignResult> DeleteAsync(Guid id, byte[] rowVersion, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ChangeAsync(id, rowVersion, allowedRooftops, "deleted", (campaign, _) =>
        {
            if (campaign.Status is CampaignStatus.Scheduled or CampaignStatus.Sending)
                return Task.FromResult<CampaignResult?>(CampaignResult.Of(CampaignOutcome.InvalidStatus));
            campaign.IsDeleted = true;
            return Task.FromResult<CampaignResult?>(null);
        }, ct);

    /// <summary>
    /// How many customers the campaign's segment matches now and the first <see cref="SampleSize"/> by (last name, first name, id).
    /// 400 when the campaign has neither or both of a saved segment and an inline definition, or the definition does not compile.
    /// </summary>
    public async Task<(CampaignResult Result, CampaignPreview? Preview)> PreviewAsync(Guid id, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var campaign = await db.Set<Campaign>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign is null || !allowedRooftops.Contains(campaign.RooftopId))
            return (CampaignResult.NotFound(), null);
        var (predicate, error) = await PredicateAsync(campaign, ct);
        if (predicate is null)
            return (CampaignResult.Invalid(error!.Value.Field, error.Value.Error), null);

        // U8: the same scope scheduling would store, from the caller's permissions.
        var scope = await ScopeAsync(campaign.TenantId, allowedRooftops, ct);
        var matching = db.Set<Customer>().AsNoTracking().Where(predicate).Where(scope.Predicate());
        var count = await matching.CountAsync(ct);
        var sample = await matching.OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ThenBy(c => c.Id).Take(SampleSize)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.CompanyName }).ToListAsync(ct);
        return (CampaignResult.Of(CampaignOutcome.Ok),
            new CampaignPreview(count, [.. sample.Select(c => new PreviewCustomer(c.Id, DisplayName(c.FirstName, c.LastName, c.CompanyName)))]));
    }

    /// <summary>U8: the audience scope for a caller holding <c>campaign.manage</c> at <paramref name="allowedRooftops"/>, under the tenant's setting.</summary>
    private async Task<AudienceScope> ScopeAsync(Guid tenantId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        await AudienceScope.ForAsync(db, allowedRooftops, await settings.GetAsync(tenantId, ct), logger, ct);

    private static string DisplayName(string? first, string? last, string? company)
    {
        var person = string.Join(' ', new[] { first, last }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return person.Length > 0 ? person : company?.Trim() ?? "";
    }

    /// <summary>
    /// The common shape of a change: scope check (404), then in one transaction (deadlock retry) the campaign row under UPDLOCK, the
    /// row-version check (412), <paramref name="apply"/> (null = go ahead), save. The new row version is returned.
    /// </summary>
    private async Task<CampaignResult> ChangeAsync(
        Guid id, byte[] rowVersion, IReadOnlySet<Guid> allowedRooftops, string what, Func<Campaign, CancellationToken, Task<CampaignResult?>> apply,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowVersion);
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var rooftop = await db.Set<Campaign>().AsNoTracking().Where(c => c.Id == id).Select(c => (Guid?)c.RooftopId).SingleOrDefaultAsync(ct);
        if (rooftop is not { } at || !allowedRooftops.Contains(at))
            return CampaignResult.NotFound();
        try
        {
            var result = await LeadTransaction.RunAsync(db, async token =>
            {
                var campaign = await db.Set<Campaign>()
                    .FromSql($"SELECT * FROM crm.Campaign WITH (UPDLOCK, ROWLOCK) WHERE Id = {id}")
                    .SingleOrDefaultAsync(token);
                if (campaign is null || !allowedRooftops.Contains(campaign.RooftopId))
                    return CampaignResult.NotFound();
                if (!campaign.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return CampaignResult.Of(CampaignOutcome.Stale);
                if (await apply(campaign, token) is { } refused)
                {
                    db.ChangeTracker.Clear();
                    return refused;
                }

                db.Entry(campaign).Property(c => c.RowVersion).OriginalValue = rowVersion;
                await db.SaveChangesAsync(token);
                return new CampaignResult(CampaignOutcome.Ok, Id: campaign.Id, RowVersion: campaign.RowVersion);
            }, ct);
            if (result.Outcome == CampaignOutcome.Ok)
                LogChanged(logger, id, what);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return CampaignResult.Of(CampaignOutcome.Stale);
        }
    }

    /// <summary>The fields of a create or edit: name, segment choice (and the inline definition compiling), the template.</summary>
    private async Task<Dictionary<string, string>> ValidateAsync(
        string? name, Guid rooftopId, Guid? segmentId, JsonElement? definition, Guid? templateId, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(name))
            errors["name"] = "Required.";
        else if (name.Trim().Length > MaxNameLength)
            errors["name"] = $"At most {MaxNameLength} characters.";
        if (segmentId is not null && definition is not null)
            errors["segmentDefinition"] = "Give segmentId or segmentDefinition, not both.";
        else if (segmentId is { } segment && !await db.Set<Segment>().AnyAsync(s => s.Id == segment, ct))
            errors["segmentId"] = "No such segment.";
        else if (definition is { } inline)
        {
            try
            {
                new SegmentCompiler(db).Compile(inline);
            }
            catch (SegmentDefinitionException e)
            {
                errors["segmentDefinition"] = e.Message;
            }
        }

        if (templateId is { } template && await TemplateErrorAsync(template, rooftopId, ct) is { } templateError)
            errors["messageTemplateId"] = templateError;
        return errors;
    }

    /// <summary>
    /// Fix round 1, for an email template only: unsubscribe links can be issued (M1: signing key and public base URL configured), the
    /// rooftop has an effective postal address (I1, CAN-SPAM: the rooftop's <c>PostalAddress</c> setting, else the tenant's), and the
    /// template body plus the longest footer fits <see cref="TemplateRenderer.MaxEmailLength"/> (M5). Messages name settings, never values.
    /// </summary>
    private async Task EmailErrorsAsync(Campaign campaign, Dictionary<string, string> errors, CancellationToken ct)
    {
        var template = await db.Set<MessageTemplate>().AsNoTracking().Where(t => t.Id == campaign.MessageTemplateId)
            .Select(t => new { t.Channel, BodyLength = t.Body.Length }).SingleAsync(ct);
        if (template.Channel != ContactChannel.Email)
            return;
        if (!tokens.CanIssueLinks)
            errors["unsubscribe"] =
                $"Email campaigns need unsubscribe links, and '{UnsubscribeOptions.SigningKeyKey}' (or '{UnsubscribeOptions.PublicBaseUrlKey}') is not configured on this server.";
        var postalAddress = (await settings.GetAsync(campaign.TenantId, ct)).Setting(CampaignSendJobHandler.PostalAddressKey, campaign.RooftopId);
        if (string.IsNullOrWhiteSpace(postalAddress))
            errors["rooftopId"] =
                $"The rooftop has no postal address (setting '{CampaignSendJobHandler.PostalAddressKey}' on the rooftop or the tenant); marketing email must carry one.";
        else if (tokens.CanIssueLinks)
        {
            var rooftopName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == campaign.RooftopId).Select(r => r.Name).SingleOrDefaultAsync(ct);
            var footer = EmailFooter.Length(rooftopName, postalAddress, tokens.LinkLength);
            if (template.BodyLength + footer > TemplateRenderer.MaxEmailLength)
                errors["messageTemplateId"] =
                    $"The template is too long for the unsubscribe footer: at most {TemplateRenderer.MaxEmailLength - footer} characters for this rooftop.";
        }
    }

    private async Task<string?> TemplateErrorAsync(Guid templateId, Guid rooftopId, CancellationToken ct)
    {
        var template = await db.Set<MessageTemplate>().AsNoTracking().Where(t => t.Id == templateId)
            .Select(t => new { t.Channel, t.RooftopId }).SingleOrDefaultAsync(ct);
        if (template is null)
            return "No such template.";
        if (template.Channel is not (ContactChannel.Sms or ContactChannel.Email))
            return "The template must be for Sms or Email.";
        if (template.RooftopId is { } at && at != rooftopId)
            return "The template belongs to another rooftop.";
        return null;
    }

    private async Task<(string Field, string Error)?> DefinitionErrorAsync(Campaign campaign, CancellationToken ct) =>
        (await PredicateAsync(campaign, ct)).Error;

    /// <summary>The compiled segment of a campaign (saved segment or inline definition), or the field error that prevents it.</summary>
    private async Task<(System.Linq.Expressions.Expression<Func<Customer, bool>>? Predicate, (string Field, string Error)? Error)> PredicateAsync(
        Campaign campaign, CancellationToken ct)
    {
        string? json;
        if (campaign.SegmentId is { } segmentId)
        {
            // Once sending, the definition used is snapshotted on the campaign beside the segment id: preview what was used.
            json = campaign.Status is CampaignStatus.Draft or CampaignStatus.Scheduled || campaign.SegmentDefinitionJson is null
                ? await db.Set<Segment>().AsNoTracking().Where(s => s.Id == segmentId).Select(s => s.DefinitionJson).SingleOrDefaultAsync(ct)
                : campaign.SegmentDefinitionJson;
            if (json is null)
                return (null, ("segmentId", "No such segment."));
            if (campaign.Status is CampaignStatus.Draft or CampaignStatus.Scheduled && campaign.SegmentDefinitionJson is not null)
                return (null, ("segmentDefinition", "Give segmentId or segmentDefinition, not both."));
        }
        else
        {
            json = campaign.SegmentDefinitionJson;
            if (json is null)
                return (null, ("segmentDefinition", "Give segmentId or segmentDefinition."));
        }

        try
        {
            return (new SegmentCompiler(db).Compile(json), null);
        }
        catch (SegmentDefinitionException e)
        {
            return (null, (campaign.SegmentId is null ? "segmentDefinition" : "segmentId", e.Message));
        }
    }

    /// <summary>JSON null or an absent value is "not given".</summary>
    private static JsonElement? Present(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } given ? given : null;

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId} {Change}.")]
    private static partial void LogChanged(ILogger logger, Guid campaignId, string change);
}
