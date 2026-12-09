using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// <c>/api/admin</c> (Plan 5 Task 10): the dealer administration API, for a dealership's own administrators and for DealerDynamo staff viewing
/// as them. Every endpoint requires <c>tenant.admin</c> at EVERY rooftop of the tenant (<see cref="PermissionRequirementExtensions.RequireTenantWidePermission{TBuilder}"/>:
/// GroupAdmin, never GeneralManager). Everything runs on the request's context, as its tenant (RLS), with the tenant id also named in the
/// queries. An impersonating operator reaches the GETs only with an impersonation session (the bare header's read set has no
/// <c>tenant.admin</c>); no endpoint here carries <c>AllowImpersonatedWrite</c>, and nothing reachable under impersonation encrypts, meters
/// or writes. Each response is shaped by a named projection (<c>…View</c> records and their <c>Project…</c> methods) that lists exactly what
/// a dealer may see: never a secret, a hint of a secret the dealer did not set, provider config (account SIDs, subaccounts, subusers),
/// webhook route keys, raw provider error text (only a reason code and a fixed message: <see cref="DealerReasonCodes"/>), Before/After audit
/// JSON, a staff member's identity (always <see cref="StaffActor"/>) or an impersonation reason.
/// <list type="bullet">
/// <item><c>GET /overview</c>: <c>{status, trialEndsAt, channels: [{channel, accountMode, live}]}</c>.</item>
/// <item><c>GET /onboarding</c>: the ops onboarding tracks, units and steps, each step <c>{step, status, updatedAt, hasProfile, adopted, reasonCode, message}</c>.</item>
/// <item><c>GET /entitlements</c>: current and future periods, <c>[{key, value, rooftopId, effectiveFrom, effectiveTo}]</c>.</item>
/// <item><c>GET /usage?rooftopId=</c> (none: the tenant-level row; a rooftop not of the tenant: 404): per channel
/// <c>{channel, periodStart, units, allowance, unlimited, blocksAtAllowance, crossed80At, crossed100At}</c>.</item>
/// <item><c>GET /lead-sources</c>: the approved third-party consent sources, <c>[{leadSourceId, leadSourceName, approvedAt}]</c>.</item>
/// <item><c>GET /connections</c>, <c>PUT /connections/{connectionId}/secret</c>: see <c>AdminEndpoints.Connections.cs</c>.</item>
/// <item><c>GET /history?take=</c> (default 50, at most 200; below 1: 400): settings, entitlement, connection, tenant status and impersonation
/// start/end audit rows, newest first, <c>[{at, action, entityType, actor}]</c>.</item>
/// </list>
/// </summary>
public static partial class AdminEndpoints
{
    public const string Permission = "tenant.admin";

    /// <summary>The actor shown for anything DealerDynamo staff did (never their identity).</summary>
    public const string StaffActor = "DealerDynamo staff";

    /// <summary>The actor shown for a change made by the platform itself (provisioning, the senders), with no user and no staff member.</summary>
    public const string SystemActor = "DealerDynamo";

    public const int DefaultHistoryTake = 50;
    public const int MaxHistoryTake = 200;

    public const string DealerOwnedMode = "DealerOwned";
    public const string ManagedMode = "Managed";

    public sealed record OverviewView(string Status, DateTime? TrialEndsAt, IReadOnlyList<ChannelView> Channels);

    public sealed record ChannelView(string Channel, string AccountMode, bool Live);

    public sealed record OnboardingView(IReadOnlyList<TrackView> Tracks);

    public sealed record TrackView(string Track, IReadOnlyList<UnitView> Units);

    public sealed record UnitView(Guid? RooftopId, IReadOnlyList<StepView> Steps);

    public sealed record StepView(string Step, string Status, DateTime? UpdatedAt, bool? HasProfile, bool Adopted, string? ReasonCode, string? Message);

    public sealed record EntitlementView(string Key, string Value, Guid? RooftopId, DateTime EffectiveFrom, DateTime? EffectiveTo);

    public sealed record UsageView(
        string Channel, DateOnly PeriodStart, int Units, int? Allowance, bool Unlimited, bool BlocksAtAllowance, DateTime? Crossed80At, DateTime? Crossed100At);

    public sealed record LeadSourceView(Guid LeadSourceId, string LeadSourceName, DateTime ApprovedAt);

    public sealed record HistoryView(DateTime At, string Action, string EntityType, string Actor);

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireTenantWidePermission(Permission).WithTags("Admin");
        // Names are the OpenAPI operation ids (Plan 5 Task 12); Produces documents the success body (the handlers return IResult).
        admin.MapGet("/overview", OverviewAsync).WithName("adminGetOverview").Produces<OverviewView>();
        admin.MapGet("/onboarding", OnboardingAsync).WithName("adminGetOnboarding").Produces<OnboardingView>();
        admin.MapGet("/entitlements", EntitlementsAsync).WithName("adminListEntitlements").Produces<List<EntitlementView>>();
        admin.MapGet("/usage", UsageAsync).WithName("adminGetUsage").Produces<List<UsageView>>();
        admin.MapGet("/lead-sources", LeadSourcesAsync).WithName("adminListLeadSources").Produces<List<LeadSourceView>>();
        admin.MapGet("/connections", ConnectionsAsync).WithName("adminListConnections").Produces<List<ConnectionView>>();
        // Never under impersonation: no AllowImpersonatedWrite (the middleware refuses it), and the handler refuses it too. A refused key answers
        // 400 (or 409) with the connection's new ETag, for a retry.
        admin.MapPut("/connections/{connectionId:guid}/secret", PutSecretAsync).WithName("adminPutConnectionSecret").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent, StatusCodes.Status400BadRequest);
        admin.MapGet("/history", HistoryAsync).WithName("adminListHistory").Produces<List<HistoryView>>();
        return app;
    }

    private static Guid TenantOf(RequestTenantContext request) =>
        request.TenantId ?? throw new InvalidOperationException("The dealer administration API needs a tenant context.");

    private static DateTime Now(TimeProvider time) => EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);

    // ---------------------------------------------------------------- overview

    private static async Task<IResult> OverviewAsync(
        RequestTenantContext request, PlatformDbContext db, IChannelLiveStatus live, TimeProvider time, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        var tenant = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => new { t.Status, t.TrialEndsAt }).SingleAsync(ct);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Where(r => r.TenantId == tenantId).Select(r => r.Id).ToListAsync(ct);
        var now = Now(time);

        // Plan 5 Task 11: every rooftop's liveness, both channels, from one load of the onboarding rows (the sending gate's rules).
        var liveRooftops = await live.LiveRooftopsAsync(db, tenantId, rooftops, ct);
        var channels = new List<ChannelView>();
        foreach (var channel in new[] { ProviderChannel.Sms, ProviderChannel.Email })
        {
            var dealerOwned = await DealerOwnedAsync(db, tenantId, channel, now, ct);
            var liveSet = channel == ProviderChannel.Sms ? liveRooftops.Sms : liveRooftops.Email;
            var liveEverywhere = rooftops.Count > 0 && rooftops.All(liveSet.Contains);
            channels.Add(ProjectChannel(channel, dealerOwned, liveEverywhere));
        }
        return TypedResults.Ok(ProjectOverview(tenant.Status, tenant.TrialEndsAt, channels));
    }

    /// <summary>
    /// Whether <paramref name="channel"/> is dealer-owned for the tenant, by the shared rules: SMS by its entitlement (as provisioning), email by
    /// its connections, else its entitlement (<see cref="ProviderConnectionService.IsDealerOwnedEmailAsync"/>, Task 9). Also the staff dealer
    /// list's <c>dealerOwned</c> (Task 11).
    /// </summary>
    internal static Task<bool> DealerOwnedAsync(PlatformDbContext db, Guid tenantId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct) =>
        channel == ProviderChannel.Email
            ? ProviderConnectionService.IsDealerOwnedEmailAsync(db, tenantId, nowUtc, ct)
            : ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, channel, nowUtc, ct);

    /// <summary>The tenant's status and trial end, and per channel its account mode and whether it is live at every rooftop.</summary>
    private static OverviewView ProjectOverview(TenantStatus status, DateTime? trialEndsAt, IReadOnlyList<ChannelView> channels) =>
        new(status.ToString(), trialEndsAt is { } end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : null, channels);

    private static ChannelView ProjectChannel(ProviderChannel channel, bool dealerOwned, bool live) =>
        new(channel.ToString(), dealerOwned ? DealerOwnedMode : ManagedMode, live);

    // ---------------------------------------------------------------- onboarding

    private static async Task<IResult> OnboardingAsync(PlatformDbContext db, OnboardingService service, CancellationToken ct)
    {
        var tracks = await service.GetOverviewAsync(db, ct);
        return TypedResults.Ok(new OnboardingView(tracks.Select(t =>
            new TrackView(t.Track.ToString(), t.Units.Select(u => new UnitView(u.RooftopId, u.Steps.Select(ProjectStep).ToList())).ToList())).ToList()));
    }

    /// <summary>
    /// A step as a dealer sees it: its name, status, when it last changed, whether a business profile is stored (business-profile steps
    /// only), whether it was adopted from the dealer's own account, and its last error as a reason code with a fixed message. Never the row
    /// id or version (dealers do not write steps), the provider's id (brand, campaign, service, subaccount SIDs, subuser names), who set it
    /// (an operator id or a job name), the throughput or the provider's text.
    /// </summary>
    private static StepView ProjectStep(OnboardingStepView s)
    {
        var (code, message) = DealerReasonCodes.Describe(s.LastError);
        return new StepView(s.Step, s.Status.ToString(), s.UpdatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, s.HasProfile, s.Adopted,
            code, message);
    }

    // ---------------------------------------------------------------- entitlements

    private static async Task<IResult> EntitlementsAsync(PlatformDbContext db, EntitlementService entitlements, TimeProvider time, CancellationToken ct)
    {
        var now = Now(time);
        var rows = await entitlements.ListAsync(db, ct);
        return TypedResults.Ok(rows.Where(e => e.EffectiveTo is null || e.EffectiveTo > now).Select(ProjectEntitlement).ToList());
    }

    /// <summary>A current or future entitlement period: key, value, rooftop and period. Never the contract reference or the grant's reason (staff's).</summary>
    private static EntitlementView ProjectEntitlement(TenantEntitlement e) =>
        new(e.Key, e.Value, e.RooftopId, DateTime.SpecifyKind(e.EffectiveFrom, DateTimeKind.Utc),
            e.EffectiveTo is { } to ? DateTime.SpecifyKind(to, DateTimeKind.Utc) : null);

    // ---------------------------------------------------------------- usage

    private static async Task<IResult> UsageAsync(
        Guid? rooftopId, RequestTenantContext request, PlatformDbContext db, UsageMeter meter, TimeProvider time, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        if (rooftopId is { } r && !await db.Set<Rooftop>().AsNoTracking().AnyAsync(x => x.Id == r && x.TenantId == tenantId, ct))
            return SettingsEndpoints.RooftopNotFound();
        return TypedResults.Ok(await UsageViewsAsync(db, meter, tenantId, rooftopId, Now(time), ct));
    }

    /// <summary>
    /// The usage of <paramref name="rooftopId"/> (null: the tenant-level row) this period, per channel, as <see cref="ProjectUsage"/> shapes it,
    /// read on <paramref name="db"/> (bound to <paramref name="tenantId"/>). Shared with the staff usage view (<c>GET /ops/tenants/{id}/usage</c>,
    /// Task 11), so dealers and staff see the same figures.
    /// </summary>
    internal static async Task<IReadOnlyList<UsageView>> UsageViewsAsync(
        PlatformDbContext db, UsageMeter meter, Guid tenantId, Guid? rooftopId, DateTime now, CancellationToken ct)
    {
        var period = await meter.PeriodStartAsync(tenantId, rooftopId, now, ct);
        var rows = await db.Set<MessageUsage>().AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.RooftopId == rooftopId && u.PeriodStart == period)
            .ToListAsync(ct);

        var views = new List<UsageView>();
        foreach (var channel in new[] { ProviderChannel.Sms, ProviderChannel.Email })
        {
            AllowanceTerms? terms;
            try
            {
                terms = await EntitlementService.AllowanceAsync(db, tenantId, rooftopId, channel == ProviderChannel.Sms, now, ct);
            }
            catch (Exception e) when (e is FormatException or OverflowException)
            {
                terms = null; // unreadable terms: the allowance gate fails open, so nothing blocks
            }
            // Mirrors AllowanceGate: a dealer-owned channel (its entitlement) is never blocked; nor an unlimited or unreadable allowance.
            var dealerOwned = await ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, channel, now, ct);
            views.Add(ProjectUsage(channel, period, rows.SingleOrDefault(u => u.Channel == channel), terms, dealerOwned));
        }
        return views;
    }

    /// <summary>A channel's usage this period: units, the allowance, whether reaching it blocks sends, and when 80% and 100% were crossed.</summary>
    private static UsageView ProjectUsage(ProviderChannel channel, DateOnly period, MessageUsage? row, AllowanceTerms? terms, bool dealerOwned) =>
        new(channel.ToString(), period, row?.Units ?? 0, terms is null || terms.Unlimited ? null : terms.Units, terms?.Unlimited ?? false,
            !dealerOwned && terms is { Unlimited: false },
            row?.Alerted80At is { } a80 ? DateTime.SpecifyKind(a80, DateTimeKind.Utc) : null,
            row?.Alerted100At is { } a100 ? DateTime.SpecifyKind(a100, DateTimeKind.Utc) : null);

    // ---------------------------------------------------------------- lead sources

    private static async Task<IResult> LeadSourcesAsync(RequestTenantContext request, PlatformDbContext db, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        var rows = await (
                from s in db.Set<ThirdPartyConsentSource>().AsNoTracking()
                join l in db.Set<LeadSource>().IgnoreQueryFilters() on s.LeadSourceId equals l.Id
                where s.TenantId == tenantId && l.TenantId == tenantId
                orderby s.ApprovedAt, s.Id
                select new { s.LeadSourceId, l.Name, s.ApprovedAt })
            .ToListAsync(ct);
        return TypedResults.Ok(rows.Select(r => ProjectLeadSource(r.LeadSourceId, r.Name, r.ApprovedAt)).ToList());
    }

    /// <summary>An approved source: which lead source and when. Never who approved it (staff) or why (staff's contract note).</summary>
    private static LeadSourceView ProjectLeadSource(Guid leadSourceId, string name, DateTime approvedAt) =>
        new(leadSourceId, name, DateTime.SpecifyKind(approvedAt, DateTimeKind.Utc));

    // ---------------------------------------------------------------- history

    private static readonly string[] HistoryEntityTypes = [nameof(TenantSetting), nameof(TenantEntitlement), nameof(ProviderConnection)];

    private const string TenantStatusAction = "Ops:SetTenantStatus";
    private const string ImpersonationStartAction = "Ops:ImpersonationStart";
    private const string ImpersonationEndAction = "Ops:ImpersonationEnd";

    private static async Task<IResult> HistoryAsync(int? take, RequestTenantContext request, PlatformDbContext db, CancellationToken ct)
    {
        if (take is < 1)
            return SettingsEndpoints.Invalid("take", $"From 1 to {MaxHistoryTake}.");
        var count = Math.Min(take ?? DefaultHistoryTake, MaxHistoryTake);
        var tenantId = TenantOf(request);
        var rows = await db.Set<AuditLog>().AsNoTracking()
            .Where(a => a.TenantId == tenantId
                        && ((HistoryEntityTypes.Contains(a.EntityType) && !a.Action.StartsWith("Read:"))
                            || (a.EntityType == nameof(Tenant) && a.Action == TenantStatusAction)
                            || (a.EntityType == nameof(ImpersonationSession) && (a.Action == ImpersonationStartAction || a.Action == ImpersonationEndAction))))
            .OrderByDescending(a => a.At).ThenByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Take(count)
            // Never BeforeJson, AfterJson, Reason, OperatorSubject or the session id: only what the projection needs to name the actor.
            .Select(a => new HistoryRow(a.At, a.Action, a.EntityType, a.UserId, a.ActorTier, a.OperatorSubject != null))
            .ToListAsync(ct);
        var userIds = rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value).Distinct().ToList();
        var names = await db.Set<User>().AsNoTracking()
            .Where(u => u.TenantId == tenantId && userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return TypedResults.Ok(rows.Select(r => ProjectHistory(r, names)).ToList());
    }

    private sealed record HistoryRow(DateTime At, string Action, string EntityType, Guid? UserId, string? ActorTier, bool HasOperator);

    /// <summary>
    /// When, what and by whom. The actor is <see cref="StaffActor"/> for anything staff did (tier Operator, an impersonated request, an
    /// <c>Ops:</c> action), else the display name of a user of this tenant, else <see cref="SystemActor"/>.
    /// </summary>
    private static HistoryView ProjectHistory(HistoryRow row, IReadOnlyDictionary<Guid, string> names)
    {
        var staff = row.HasOperator || row.ActorTier == Data.Auditing.AuditSettings.ImpersonationTier
                    || row.Action.StartsWith(Data.Auditing.AuditSettings.OpsPrefix, StringComparison.Ordinal);
        var actor = staff ? StaffActor
            : row.UserId is { } id && names.TryGetValue(id, out var name) ? name
            : SystemActor;
        return new HistoryView(DateTime.SpecifyKind(row.At, DateTimeKind.Utc), row.Action, row.EntityType, actor);
    }
}
