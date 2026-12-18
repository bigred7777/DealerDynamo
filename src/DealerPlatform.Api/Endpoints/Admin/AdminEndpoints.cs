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
using DealerPlatform.Security.People;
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
/// JSON (People entries: only the role names their own rows keep), a staff member's identity (always <see cref="StaffActor"/>) or an impersonation reason.
/// <list type="bullet">
/// <item><c>GET /overview</c>: <c>{name, status, trialEndsAt, channels: [{channel, accountMode, live}], rooftops: [{rooftopId, name}]}</c>
/// (Plan 7 Task 1: the dealer's name and every store of the dealer, by name; staff in a session cannot call <c>/api/me</c>).</item>
/// <item><c>GET /onboarding</c>: the ops onboarding tracks, units and steps, each step <c>{step, status, updatedAt, hasProfile, adopted, reasonCode, message}</c>.</item>
/// <item><c>GET /entitlements</c>: current and future periods, <c>[{key, value, rooftopId, effectiveFrom, effectiveTo}]</c>.</item>
/// <item><c>GET /usage?rooftopId=</c> (none: the tenant-level row; a rooftop not of the tenant: 404): per channel
/// <c>{channel, periodStart, units, allowance, unlimited, blocksAtAllowance, crossed80At, crossed100At}</c>.</item>
/// <item><c>GET /usage/stores</c> (Plan 7 Task 1): every unit in one request, <c>[{rooftopId, usage}]</c>: the tenant-level entry first, then
/// each store by name; the same figures as <c>GET /usage</c> (the staff usage view's loop, <see cref="UsageByUnitAsync"/>).</item>
/// <item><c>GET /lead-sources</c>: the approved third-party consent sources, <c>[{leadSourceId, leadSourceName, approvedAt}]</c>.</item>
/// <item><c>GET /connections</c>, <c>PUT /connections/{connectionId}/secret</c>: see <c>AdminEndpoints.Connections.cs</c>.</item>
/// <item><c>GET /history?take=</c> (default 50, at most 200; below 1: 400): settings, entitlement, connection, tenant status, impersonation
/// start/end and People audit rows, newest first, <c>[{at, action, entityType, actor, what, settingKey, rooftopId, person}]</c>, one row per
/// change (Plan 7 Task 1, user management Task 3: see <see cref="HistoryAsync"/>).</item>
/// <item><c>GET /people</c>, <c>GET /people/options</c> (user management Task 2): see <c>AdminEndpoints.People.cs</c>.</item>
/// <item><c>POST /people</c>, <c>PUT /people/{id}</c>, <c>POST /people/{id}/invitation</c>, <c>/deactivate</c>, <c>/reactivate</c> (user management
/// Task 3): see <c>AdminEndpoints.PeopleWrites.cs</c>.</item>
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

    public sealed record OverviewView(string Name, string Status, DateTime? TrialEndsAt, IReadOnlyList<ChannelView> Channels, IReadOnlyList<RooftopView> Rooftops);

    /// <summary>A store of the dealer: its id and name (business data).</summary>
    public sealed record RooftopView(Guid RooftopId, string Name);

    public sealed record ChannelView(string Channel, string AccountMode, bool Live);

    public sealed record OnboardingView(IReadOnlyList<TrackView> Tracks);

    public sealed record TrackView(string Track, IReadOnlyList<UnitView> Units);

    public sealed record UnitView(Guid? RooftopId, IReadOnlyList<StepView> Steps);

    public sealed record StepView(string Step, string Status, DateTime? UpdatedAt, bool? HasProfile, bool Adopted, string? ReasonCode, string? Message);

    public sealed record EntitlementView(string Key, string Value, Guid? RooftopId, DateTime EffectiveFrom, DateTime? EffectiveTo);

    public sealed record UsageView(
        string Channel, DateOnly PeriodStart, int Units, int? Allowance, bool Unlimited, bool BlocksAtAllowance, DateTime? Crossed80At, DateTime? Crossed100At);

    public sealed record LeadSourceView(Guid LeadSourceId, string LeadSourceName, DateTime ApprovedAt);

    /// <summary>
    /// A history entry. <see cref="Person"/> (user management Task 3): set on People entries only (<see cref="HistoryWhat.Person"/>), null on
    /// every other entry.
    /// </summary>
    public sealed record HistoryView(
        DateTime At, string Action, string EntityType, string Actor, string What, string? SettingKey, Guid? RooftopId, HistoryPersonView? Person);

    /// <summary>
    /// Who a People entry is about and, for an invitation (<c>after</c>: what they were given) and a roles change (<c>before</c> and <c>after</c>),
    /// their role names per store; null otherwise. <see cref="PersonName"/> is the person's name now (null if they are not found).
    /// <see cref="Administrator"/>: for an invitation (<c>People:Invited</c>), whether the person was invited as an administrator; null on every
    /// other entry.
    /// </summary>
    public sealed record HistoryPersonView(
        Guid PersonId, string? PersonName, IReadOnlyList<HistoryRolesView>? Before, IReadOnlyList<HistoryRolesView>? After, bool? Administrator);

    /// <summary>A store's roles in a People entry, by role name in template order.</summary>
    public sealed record HistoryRolesView(Guid RooftopId, IReadOnlyList<string> Roles);

    /// <summary>A unit's usage this period (Plan 7 Task 1): <c>rooftopId</c> null for the tenant-level entry.</summary>
    public sealed record StoreUsageView(Guid? RooftopId, IReadOnlyList<UsageView> Usage);

    /// <summary>What a history row is about (<see cref="HistoryView.What"/>).</summary>
    public static class HistoryWhat
    {
        public const string Setting = "Setting";
        public const string ContractLimit = "ContractLimit";
        public const string Connection = "Connection";
        public const string AccountStatus = "AccountStatus";
        public const string StaffView = "StaffView";

        /// <summary>User management Task 3: a change to one of the dealership's people (<see cref="PeopleActions"/>).</summary>
        public const string Person = "Person";

        public static readonly string[] All = [Setting, ContractLimit, Connection, AccountStatus, StaffView, Person];
    }

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireTenantWidePermission(Permission).WithTags("Admin");
        // Names are the OpenAPI operation ids (Plan 5 Task 12); Produces documents the success body (the handlers return IResult).
        admin.MapGet("/overview", OverviewAsync).WithName("adminGetOverview").Produces<OverviewView>();
        admin.MapGet("/onboarding", OnboardingAsync).WithName("adminGetOnboarding").Produces<OnboardingView>();
        admin.MapGet("/entitlements", EntitlementsAsync).WithName("adminListEntitlements").Produces<List<EntitlementView>>();
        admin.MapGet("/usage", UsageAsync).WithName("adminGetUsage").Produces<List<UsageView>>();
        admin.MapGet("/usage/stores", UsageByStoreAsync).WithName("adminGetUsageByStore").Produces<List<StoreUsageView>>();
        admin.MapGet("/lead-sources", LeadSourcesAsync).WithName("adminListLeadSources").Produces<List<LeadSourceView>>();
        admin.MapGet("/connections", ConnectionsAsync).WithName("adminListConnections").Produces<List<ConnectionView>>();
        // Never under impersonation: no AllowImpersonatedWrite (the middleware refuses it), and the handler refuses it too. A refused key answers
        // 400 (or 409) with the connection's new ETag, for a retry.
        admin.MapPut("/connections/{connectionId:guid}/secret", PutSecretAsync).WithName("adminPutConnectionSecret").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent, StatusCodes.Status400BadRequest);
        admin.MapGet("/history", HistoryAsync).WithName("adminListHistory").Produces<List<HistoryView>>();
        // User management Task 2: the People page (read side): see AdminEndpoints.People.cs.
        MapPeople(admin);
        // User management Task 3: the People writes (none under impersonation): see AdminEndpoints.PeopleWrites.cs.
        MapPeopleWrites(admin);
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
        var tenant = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => new { t.Name, t.Status, t.TrialEndsAt }).SingleAsync(ct);
        // Every store of the tenant (RLS: its rows only; the id is named too), by name.
        var stores = await db.Set<Rooftop>().AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.Name).ThenBy(r => r.Id)
            .Select(r => new RooftopView(r.Id, r.Name)).ToListAsync(ct);
        var rooftops = stores.Select(r => r.RooftopId).ToList();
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
        return TypedResults.Ok(ProjectOverview(tenant.Name, tenant.Status, tenant.TrialEndsAt, channels, stores));
    }

    /// <summary>
    /// Whether <paramref name="channel"/> is dealer-owned for the tenant, by the single shared rule (final review B2: the connection decides,
    /// else the entitlement; <see cref="ProviderConnectionService.IsDealerOwnedAsync"/>). Also the staff dealer list's <c>dealerOwned</c> (Task 11).
    /// </summary>
    internal static Task<bool> DealerOwnedAsync(PlatformDbContext db, Guid tenantId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct) =>
        ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, channel, nowUtc, ct);

    /// <summary>
    /// The tenant's name, status and trial end, per channel its account mode and whether it is live at every rooftop, and its stores by name.
    /// </summary>
    private static OverviewView ProjectOverview(
        string name, TenantStatus status, DateTime? trialEndsAt, IReadOnlyList<ChannelView> channels, IReadOnlyList<RooftopView> rooftops) =>
        new(name, status.ToString(), trialEndsAt is { } end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : null, channels, rooftops);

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

    private static async Task<IResult> UsageByStoreAsync(
        RequestTenantContext request, PlatformDbContext db, UsageMeter meter, TimeProvider time, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        return TypedResults.Ok(await UsageByUnitAsync(db, meter, tenantId, Now(time), ct));
    }

    /// <summary>
    /// Every unit's usage this period on <paramref name="db"/> (bound to <paramref name="tenantId"/>): the tenant-level entry first, then each
    /// rooftop of the tenant (RLS) by name, each as <see cref="UsageViewsAsync"/> gives it. Shared by <c>GET /api/admin/usage/stores</c> and the
    /// staff usage view without a rooftop (<c>GET /ops/tenants/{id}/usage</c>), so both show the same figures. About five to nine small queries
    /// per unit (the period, the usage rows, and per channel the allowance and the account mode).
    /// </summary>
    internal static async Task<List<StoreUsageView>> UsageByUnitAsync(PlatformDbContext db, UsageMeter meter, Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<Guid?> units = [null];
        units.AddRange(await db.Set<Rooftop>().AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id).ToListAsync(ct));
        var result = new List<StoreUsageView>(units.Count);
        foreach (var unit in units)
            result.Add(new StoreUsageView(unit, await UsageViewsAsync(db, meter, tenantId, unit, now, ct)));
        return result;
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
            // Mirrors AllowanceGate (same single rule, final review A7/B2): a dealer-owned channel is never blocked; nor an unlimited or unreadable allowance.
            var dealerOwned = await DealerOwnedAsync(db, tenantId, channel, now, ct);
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

    /// <summary>
    /// Fix round 1: the only actions of <see cref="HistoryEntityTypes"/> rows the history shows: the audit interceptor's entity changes. Everything
    /// else on those types is left out: <c>Read:</c> rows, the <c>Ops:</c> rows written beside an entity row, and the third-party consent kill
    /// switch's <c>ThirdPartyConsent:KillSwitch</c> (its entity Update already says the limit ended) and <c>ThirdPartyConsent:KillSwitchDown</c>
    /// (an operator alert, not a change to the dealer's account).
    /// </summary>
    private static readonly string[] HistoryEntityActions =
        [Data.Auditing.AuditSettings.Insert, Data.Auditing.AuditSettings.Update, Data.Auditing.AuditSettings.Delete];

    private const string TenantStatusAction = "Ops:SetTenantStatus";
    private const string ImpersonationStartAction = "Ops:ImpersonationStart";
    private const string ImpersonationEndAction = "Ops:ImpersonationEnd";

    /// <summary>
    /// <c>GET /history</c>. One row per change (Plan 7 Task 1): a staff change through <c>/ops</c> writes the entity row (tier Operator) and an
    /// <c>Ops:</c> row in the same transaction; only the entity row is returned, so the filter keeps only the entity changes (Insert, Update,
    /// Delete: <see cref="HistoryEntityActions"/>) of a setting, entitlement or connection, in SQL, before <c>take</c>. Rows: those entity rows of
    /// TenantSetting, TenantEntitlement and ProviderConnection, <c>Ops:SetTenantStatus</c> of the tenant, and <c>Ops:ImpersonationStart</c>/<c>End</c>.
    /// User management Task 3: the People rows of <c>User</c> (<see cref="PeopleActions.All"/>) and the staff console's <c>Ops:ResendInvite</c>
    /// ("invitation sent again" by staff), with <c>person</c>: the person's id and current name and, for <c>People:Invited</c> and
    /// <c>People:RolesChanged</c>, the role names per store their row keeps (<see cref="PeopleAuditData"/>, written by the People endpoints with
    /// ids and role names only; no other row's JSON is read). The <c>User</c> and <c>UserRooftopRole</c> entity rows are not shown.
    /// <c>what</c> names the kind (<see cref="HistoryWhat"/>). <c>settingKey</c> and <c>rooftopId</c> of a setting row come from SQL only
    /// (<see cref="SettingKeysAsync"/>): the key and store never change for a row, and no value leaves the database. <c>rooftopId</c> of a
    /// contract limit or connection row is that row's own (rows that are never deleted). No values, reasons, staff identities or session ids.
    /// </summary>
    private static async Task<IResult> HistoryAsync(int? take, RequestTenantContext request, PlatformDbContext db, PeopleDirectory people, CancellationToken ct)
    {
        if (take is < 1)
            return SettingsEndpoints.Invalid("take", $"From 1 to {MaxHistoryTake}.");
        var count = Math.Min(take ?? DefaultHistoryTake, MaxHistoryTake);
        var tenantId = TenantOf(request);
        var rows = await db.Set<AuditLog>().AsNoTracking()
            .Where(a => a.TenantId == tenantId
                        && ((HistoryEntityTypes.Contains(a.EntityType) && HistoryEntityActions.Contains(a.Action))
                            || (a.EntityType == nameof(Tenant) && a.Action == TenantStatusAction)
                            || (a.EntityType == nameof(ImpersonationSession) && (a.Action == ImpersonationStartAction || a.Action == ImpersonationEndAction))
                            || (a.EntityType == nameof(User) && PersonHistoryActions.Contains(a.Action))))
            .OrderByDescending(a => a.At).ThenByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Take(count)
            // Never BeforeJson, AfterJson, Reason, OperatorSubject or the session id: only what the projection needs to name the actor and the thing.
            .Select(a => new HistoryRow(a.At, a.Action, a.EntityType, a.EntityId, a.UserId, a.ActorTier, a.OperatorSubject != null,
                a.EntityType == nameof(User) && PeopleActions.WithRoles.Contains(a.Action) ? a.AfterJson : null))
            .ToListAsync(ct);
        // The actors, and the people the People entries are about: their current names through the directory (one query for all of them;
        // a name that does not decrypt is PeopleDirectory.UnavailableName).
        var userIds = rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value)
            .Concat(rows.Where(r => r.EntityType == nameof(User)).Select(r => r.EntityId)).Distinct().ToList();
        var names = await people.NamesOfAsync(db, userIds, ct);

        var settingIds = rows.Where(r => r.EntityType == nameof(TenantSetting)).Select(r => r.EntityId).Distinct().ToList();
        var settings = await SettingKeysAsync(db, tenantId, settingIds, ct);
        var limitIds = rows.Where(r => r.EntityType == nameof(TenantEntitlement)).Select(r => r.EntityId).Distinct().ToList();
        var limits = limitIds.Count == 0 ? new Dictionary<Guid, Guid?>()
            : await db.Set<TenantEntitlement>().AsNoTracking().Where(e => e.TenantId == tenantId && limitIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.RooftopId, ct);
        var connectionIds = rows.Where(r => r.EntityType == nameof(ProviderConnection)).Select(r => r.EntityId).Distinct().ToList();
        var connections = connectionIds.Count == 0 ? new Dictionary<Guid, Guid?>()
            : await db.Set<ProviderConnection>().AsNoTracking().Where(c => c.TenantId == tenantId && connectionIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.RooftopId, ct);

        return TypedResults.Ok(rows.Select(r =>
        {
            (string? key, Guid? rooftop) = r.EntityType switch
            {
                nameof(TenantSetting) => settings.TryGetValue(r.EntityId, out var k) ? (k.Key, k.RooftopId) : (null, null),
                nameof(TenantEntitlement) => (null, limits.GetValueOrDefault(r.EntityId)),
                nameof(ProviderConnection) => (null, connections.GetValueOrDefault(r.EntityId)),
                _ => ((string?)null, (Guid?)null),
            };
            return ProjectHistory(r, names, key, rooftop);
        }).ToList());
    }

    private sealed record SettingKeyRow(Guid EntityId, string? Key, Guid? RooftopId);

    private const string SettingKeysSqlHead = """
        SELECT a.EntityId AS EntityId,
               CASE WHEN ISJSON(COALESCE(a.AfterJson, a.BeforeJson)) = 1
                    THEN JSON_VALUE(COALESCE(a.AfterJson, a.BeforeJson), '$.Key') END AS [Key],
               CASE WHEN ISJSON(COALESCE(a.AfterJson, a.BeforeJson)) = 1
                    THEN TRY_CONVERT(uniqueidentifier, JSON_VALUE(COALESCE(a.AfterJson, a.BeforeJson), '$.RooftopId')) END AS RooftopId
        FROM platform.AuditLog a
        WHERE a.TenantId = @tenant AND a.EntityType = N'TenantSetting'
          AND (a.Action IN (N'Insert', N'Delete') OR a.Action LIKE N'Ops:%')
          AND a.EntityId IN (
        """;

    private const string SettingKeysSqlMiddle = """
        )
        UNION ALL
        SELECT s.Id, s.[Key], s.RooftopId
        FROM platform.TenantSetting s
        WHERE s.TenantId = @tenant AND s.Id IN (
        """;

    /// <summary>
    /// The key and store of each setting row in <paramref name="settingIds"/>, read in SQL so that no value (or any other audit JSON) reaches this
    /// process: <c>JSON_VALUE</c> of <c>$.Key</c> and <c>$.RooftopId</c> from the row's Insert (<c>AfterJson</c>), Delete (<c>BeforeJson</c>) and
    /// <c>Ops:</c> setting rows (<c>AfterJson</c> names the key and store), and the live row. A row's key and store never change, so any source is
    /// right; an Update carries only the value, so it is never a source. A row with no source (none expected) has no key.
    /// </summary>
    private static async Task<Dictionary<Guid, (string Key, Guid? RooftopId)>> SettingKeysAsync(
        PlatformDbContext db, Guid tenantId, IReadOnlyList<Guid> settingIds, CancellationToken ct)
    {
        if (settingIds.Count == 0)
            return new Dictionary<Guid, (string Key, Guid? RooftopId)>();
        // One parameter per id (at most MaxHistoryTake), each used in both IN lists: no OPENJSON (fix round 1: no compatibility-level 130 need).
        var parameters = settingIds.Select((id, i) => new Microsoft.Data.SqlClient.SqlParameter($"@id{i}", System.Data.SqlDbType.UniqueIdentifier) { Value = id })
            .ToList<object>();
        var tenant = new Microsoft.Data.SqlClient.SqlParameter("@tenant", System.Data.SqlDbType.UniqueIdentifier) { Value = tenantId };
        parameters.Add(tenant);
        var idList = string.Join(", ", settingIds.Select((_, i) => $"@id{i}"));
        // Fix round 1: JSON_VALUE raises an error on malformed JSON. Today the CK_AuditLog_BeforeJson/AfterJson constraints (ISJSON) keep
        // malformed JSON out, so the ISJSON guard in the text is defence in depth: should a bad row ever get in, it gives no key instead of
        // failing the whole history. JSON of an unexpected shape (no Key, a Key that is not text or not in the catalog) gives no key either.
        // Only the generated parameter names (@id0, @id1, ...) are spliced into the text; every value travels as a parameter.
        var sql = string.Concat(SettingKeysSqlHead, idList, SettingKeysSqlMiddle, idList, ")");
        var found = await db.Database.SqlQueryRaw<SettingKeyRow>(sql, parameters.ToArray()).ToListAsync(ct);
        var result = new Dictionary<Guid, (string Key, Guid? RooftopId)>();
        foreach (var row in found.Where(r => !string.IsNullOrEmpty(r.Key) && SettingsCatalog.All.ContainsKey(r.Key)))
            result.TryAdd(row.EntityId, (row.Key!, row.RooftopId));
        return result;
    }

    /// <summary>The People actions History shows: the People endpoints' own, and the staff console's re-send.</summary>
    private static readonly string[] PersonHistoryActions = [.. PeopleActions.All, PeopleActions.StaffResend];

    private sealed record HistoryRow(
        DateTime At, string Action, string EntityType, Guid EntityId, Guid? UserId, string? ActorTier, bool HasOperator, string? PersonJson);

    /// <summary>
    /// When, what and by whom. The actor is <see cref="StaffActor"/> for anything staff did (tier Operator, an impersonated request, an
    /// <c>Ops:</c> action), else the display name of a user of this tenant, else <see cref="SystemActor"/>. <c>what</c> by the row's entity type.
    /// </summary>
    private static HistoryView ProjectHistory(HistoryRow row, IReadOnlyDictionary<Guid, string> names, string? settingKey, Guid? rooftopId)
    {
        var staff = row.HasOperator || row.ActorTier == Data.Auditing.AuditSettings.ImpersonationTier
                    || row.Action.StartsWith(Data.Auditing.AuditSettings.OpsPrefix, StringComparison.Ordinal);
        var actor = staff ? StaffActor
            : row.UserId is { } id && names.TryGetValue(id, out var name) ? name
            : SystemActor;
        var what = row.EntityType switch
        {
            nameof(TenantSetting) => HistoryWhat.Setting,
            nameof(TenantEntitlement) => HistoryWhat.ContractLimit,
            nameof(ProviderConnection) => HistoryWhat.Connection,
            nameof(Tenant) => HistoryWhat.AccountStatus,
            nameof(ImpersonationSession) => HistoryWhat.StaffView,
            nameof(User) => HistoryWhat.Person,
            _ => throw new InvalidOperationException($"History row of an unexpected entity type {row.EntityType}."),
        };
        var person = row.EntityType == nameof(User) ? ProjectHistoryPerson(row, names) : null;
        return new HistoryView(DateTime.SpecifyKind(row.At, DateTimeKind.Utc), row.Action, row.EntityType, actor, what, settingKey, rooftopId, person);
    }

    /// <summary>
    /// The person of a People entry: id, current name and the role names their row keeps (an invitation: <c>after</c>, and whether they were
    /// invited as an administrator; a roles change: <c>before</c> and <c>after</c>). JSON of an unexpected shape gives no roles rather than failing the whole history.
    /// </summary>
    private static HistoryPersonView ProjectHistoryPerson(HistoryRow row, IReadOnlyDictionary<Guid, string> names)
    {
        PeopleAuditData? data = null;
        if (row.PersonJson is { } json)
        {
            try
            {
                data = System.Text.Json.JsonSerializer.Deserialize<PeopleAuditData>(json, Data.Auditing.AuditSettings.Json);
            }
            catch (System.Text.Json.JsonException)
            {
                data = null;
            }
        }
        static List<HistoryRolesView>? Roles(IReadOnlyList<PeopleAuditStore>? stores) =>
            stores?.Where(s => s is not null).Select(s => new HistoryRolesView(s.RooftopId, [.. s.Roles ?? []])).ToList();
        var administrator = row.Action == PeopleActions.Invited ? data?.Administrator : null;
        return new HistoryPersonView(row.EntityId, names.GetValueOrDefault(row.EntityId), Roles(data?.Before), Roles(data?.After), administrator);
    }
}
