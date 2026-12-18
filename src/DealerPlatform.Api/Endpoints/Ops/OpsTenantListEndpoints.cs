using System.Data;
using System.Text;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using TenantSummary = DealerPlatform.Api.Endpoints.OpsEndpoints.TenantSummary;
using ChannelSummary = DealerPlatform.Api.Endpoints.OpsEndpoints.ChannelSummary;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// The staff dealer list and a dealer's summary and usage (Plan 5 Task 11, ruling R11). A full operator session; the platform login
/// (dp_platform) on connections of its own. Nothing here writes. Suspended and Closed tenants are listed and summarised like any other.
/// <list type="bullet">
/// <item><c>GET /ops/tenants?search=&amp;status=&amp;includeClosed=&amp;skip=&amp;take=</c> (registered in <see cref="OpsEndpoints"/>'s group) →
/// <c>{total, items: [TenantSummary]}</c>. The page comes from <c>platform.Tenant</c> on a connection with NO tenant in SESSION_CONTEXT (its
/// filter predicate shows the platform role every tenant, and nothing else is readable there), in ONE parameterised query that does the search
/// (<c>Name LIKE</c>, with <c>%</c>, <c>_</c> and <c>[</c> escaped so they are literal; at most <see cref="MaxSearchLength"/> characters, else
/// 400), the status filter (Trial, Active, Suspended or Closed, else 400), the include-closed rule (Closed rows only with
/// <c>includeClosed=true</c> or <c>status=Closed</c>), the stable order (Name, then Id), the paging (<c>take</c> clamped to
/// 1..<see cref="MaxTake"/>, default <see cref="DefaultTake"/>; <c>skip</c> at least 0) and the total. Then each listed tenant's figures
/// (<see cref="SummariseAsync"/>) are read inside THAT tenant's own context, at most <see cref="SummaryConcurrency"/> at a time; one tenant's
/// failure marks only its row <c>summaryAvailable: false</c> (logged with the tenant id and exception type only).</item>
/// <item><c>GET /ops/tenants/{id}</c>: that tenant's summary row plus its rooftops <c>[{id, name, timeZone}]</c> and its
/// <c>pendingAdministrators [{userId, displayName}]</c> (people invited as administrators who have not joined; no address); unknown: 404.</item>
/// <item><c>GET /ops/tenants/{id}/usage?rooftopId=</c>: <c>[{rooftopId, usage}]</c>, where <c>usage</c> is exactly what the dealer's
/// <c>GET /api/admin/usage?rooftopId=</c> returns (<see cref="AdminEndpoints.UsageViewsAsync"/>): with <c>rooftopId</c>, that rooftop only (a
/// rooftop not of the tenant: 404); without, the tenant-level entry (<c>rooftopId: null</c>) then one per rooftop. Unknown tenant: 404.</item>
/// </list>
/// The two tenant routes refuse the impersonation header (403), like the other <c>/ops/tenants/{id}/…</c> routes
/// (<see cref="OpsSettingsEndpoints.OperatorGroup"/>).
/// </summary>
public static partial class OpsTenantListEndpoints
{
    public const int DefaultTake = 50;
    public const int MaxTake = 100;
    public const int MaxSearchLength = 100;

    /// <summary>How many tenants' summaries are read at once (each on its own connection).</summary>
    public const int SummaryConcurrency = 4;

    public sealed record TenantPage(int Total, IReadOnlyList<TenantSummary> Items);

    public sealed record RooftopView(Guid Id, string Name, string? TimeZone);

    /// <summary>
    /// The <see cref="TenantSummary"/> fields of one tenant, plus its rooftops, plus <see cref="PendingAdministrators"/>: the dealership's people
    /// who were invited as administrators and have not joined (for "Send invitation again", <c>resendInvite</c>).
    /// </summary>
    public sealed record TenantDetail(
        Guid Id, string Name, string Status, DateTime? TrialEndsAt, DateTime CreatedAt, int? RooftopCount, ChannelSummary? Sms, ChannelSummary? Email,
        bool SummaryAvailable, IReadOnlyList<RooftopView> Rooftops, IReadOnlyList<PendingAdministrator> PendingAdministrators);

    /// <summary>
    /// A person of the dealership who is Invited, has never joined (no sign-in account) and holds the administrator permission at every store
    /// (<see cref="PeopleRoles.AdministratorIds"/>: Group Admin at every store). Their id and name only: never their address. Nothing else about
    /// the dealer's people is shown to staff.
    /// </summary>
    public sealed record PendingAdministrator(Guid UserId, string DisplayName);

    /// <summary>A rooftop's usage (null: the tenant-level row), as the dealer's own usage view shows it.</summary>
    public sealed record RooftopUsage(Guid? RooftopId, IReadOnlyList<AdminEndpoints.UsageView> Usage);

    /// <summary>What <see cref="SummariseAsync"/> reads in the tenant's context.</summary>
    internal sealed record TenantFigures(int RooftopCount, ChannelSummary Sms, ChannelSummary Email);

    private sealed record TenantRow(Guid Id, string Name, string Status, DateTime? TrialEndsAt, DateTime CreatedAt);

    public static IEndpointRouteBuilder MapOpsTenantListEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}", "Tenant details");
        group.MapGet("", DetailAsync).WithName("getTenant").Produces<TenantDetail>();
        group.MapGet("/usage", UsageAsync).WithName("getTenantUsage").Produces<List<RooftopUsage>>();
        return app;
    }

    // ---------------------------------------------------------------- the list

    /// <summary>One query: the filtered set's total, LEFT JOINed to the requested page (so a page past the end still carries the total).</summary>
    private const string PageSql = """
        WITH Filtered AS (
            SELECT Id, Name, Status, TrialEndsAt, CreatedAt
            FROM platform.Tenant
            WHERE (@Pattern IS NULL OR Name LIKE @Pattern ESCAPE N'\')
              AND (@Status IS NULL OR Status = @Status)
              AND (@IncludeClosed = 1 OR Status <> N'Closed'))
        SELECT c.Total, p.Id, p.Name, p.Status, p.TrialEndsAt, p.CreatedAt
        FROM (SELECT COUNT(*) AS Total FROM Filtered) AS c
        LEFT JOIN (SELECT Id, Name, Status, TrialEndsAt, CreatedAt FROM Filtered
                   ORDER BY Name, Id OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY) AS p ON 1 = 1
        ORDER BY p.Name, p.Id;
        """;

    internal static async Task<IResult> ListAsync(
        string? search, string? status, bool? includeClosed, int? skip, int? take, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, IChannelLiveStatus live, TimeProvider time, ILoggerFactory loggers, CancellationToken ct)
    {
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        if (term is { Length: > MaxSearchLength })
            return SettingsEndpoints.Invalid("search", $"At most {MaxSearchLength} characters.");
        TenantStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            // By name only (no numbers, no comma lists).
            var name = Enum.GetNames<TenantStatus>().FirstOrDefault(n => string.Equals(n, status.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name is null)
                return SettingsEndpoints.Invalid("status", "Must be Trial, Active, Suspended or Closed.");
            statusFilter = Enum.Parse<TenantStatus>(name);
        }
        var pageSize = Math.Clamp(take ?? DefaultTake, 1, MaxTake);
        var offset = Math.Max(skip ?? 0, 0);
        var withClosed = includeClosed == true || statusFilter == TenantStatus.Closed;

        var subject = OpsEndpoints.Subject(context);
        var log = Logger(loggers);
        var total = 0;
        var rows = new List<TenantRow>();
        // No tenant in SESSION_CONTEXT: platform.Tenant's FILTER predicate shows dp_platform every tenant; nothing else is readable.
        await using (var connection = await OpsEndpoints.OpenAsync(connections, null, subject, request, ct))
        await using (var command = new SqlCommand(PageSql, connection))
        {
            command.Parameters.Add(new SqlParameter("@Pattern", SqlDbType.NVarChar, 2 * MaxSearchLength + 2) { Value = term is null ? DBNull.Value : LikeContains(term) });
            command.Parameters.Add(new SqlParameter("@Status", SqlDbType.NVarChar, 32) { Value = statusFilter is { } s ? s.ToString() : DBNull.Value });
            command.Parameters.Add(new SqlParameter("@IncludeClosed", SqlDbType.Bit) { Value = withClosed });
            command.Parameters.Add(new SqlParameter("@Skip", SqlDbType.Int) { Value = offset });
            command.Parameters.Add(new SqlParameter("@Take", SqlDbType.Int) { Value = pageSize });
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                total = reader.GetInt32(0);
                if (reader.IsDBNull(1))
                    continue; // the page is empty: only the total
                rows.Add(new TenantRow(reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                    DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)));
            }
        }

        // Each row's figures in its own tenant's context, a bounded number at a time (at most MaxTake tenants per request).
        var now = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);
        var figures = new TenantFigures?[rows.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Count), new ParallelOptions { MaxDegreeOfParallelism = SummaryConcurrency, CancellationToken = ct },
            async (i, token) =>
            {
                figures[i] = await TrySummariseAsync(connections, subject, request, live, now, rows[i].Id, log, token);
            });

        LogListed(log, subject, rows.Count, total);
        return TypedResults.Ok(new TenantPage(total, rows.Select((r, i) => Summary(r, figures[i])).ToList()));
    }

    /// <summary>A <c>LIKE … ESCAPE '\'</c> pattern matching <paramref name="term"/> anywhere, with every wildcard character in it literal.</summary>
    internal static string LikeContains(string term)
    {
        var pattern = new StringBuilder(term.Length * 2 + 2).Append('%');
        foreach (var c in term)
        {
            if (c is '\\' or '%' or '_' or '[')
                pattern.Append('\\');
            pattern.Append(c);
        }
        return pattern.Append('%').ToString();
    }

    private static TenantSummary Summary(TenantRow row, TenantFigures? figures) =>
        new(row.Id, row.Name, row.Status, row.TrialEndsAt, row.CreatedAt, figures?.RooftopCount, figures?.Sms, figures?.Email, figures is not null);

    /// <summary>
    /// <see cref="SummariseAsync"/> on a new platform-login connection pinned to <paramref name="tenantId"/> (read-only SESSION_CONTEXT, as every
    /// <c>/ops/tenants/{id}/…</c> endpoint), or null when it fails for any reason but the request's cancellation (logged: tenant id and exception
    /// type only; never the message, which may quote data).
    /// </summary>
    private static async Task<TenantFigures?> TrySummariseAsync(
        ApiConnectionStrings connections, string subject, RequestTenantContext request, IChannelLiveStatus live, DateTime now, Guid tenantId, ILogger log,
        CancellationToken ct)
    {
        try
        {
            await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            return await SummariseAsync(db, tenantId, live, now, ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogSummaryFailed(log, tenantId, e.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The tenant's rooftop count and per channel <c>{rooftops, liveRooftops, dealerOwned}</c>, read on <paramref name="db"/> (bound to
    /// <paramref name="tenantId"/>; RLS keeps every other tenant's rows out). Liveness for all rooftops and both channels comes from one load of
    /// the onboarding rows (<see cref="IChannelLiveStatus.LiveRooftopsAsync"/>, the sending gate's rules); dealer-owned from the shared helper
    /// (<see cref="AdminEndpoints.DealerOwnedAsync"/>, as the dealer's overview shows it).
    /// </summary>
    internal static async Task<TenantFigures> SummariseAsync(PlatformDbContext db, Guid tenantId, IChannelLiveStatus live, DateTime now, CancellationToken ct)
    {
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Where(r => r.TenantId == tenantId).Select(r => r.Id).ToListAsync(ct);
        var liveRooftops = await live.LiveRooftopsAsync(db, tenantId, rooftops, ct);
        var smsOwned = await AdminEndpoints.DealerOwnedAsync(db, tenantId, ProviderChannel.Sms, now, ct);
        var emailOwned = await AdminEndpoints.DealerOwnedAsync(db, tenantId, ProviderChannel.Email, now, ct);
        return new TenantFigures(rooftops.Count,
            new ChannelSummary(rooftops.Count, liveRooftops.Sms.Count, smsOwned),
            new ChannelSummary(rooftops.Count, liveRooftops.Email.Count, emailOwned));
    }

    // ---------------------------------------------------------------- one tenant

    private static async Task<IResult> DetailAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, IChannelLiveStatus live, TimeProvider time,
        PeopleDirectory people, ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        var tenant = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.Status, t.TrialEndsAt, t.CreatedAt }).SingleOrDefaultAsync(ct);
        if (tenant is null)
            return OpsSettingsEndpoints.TenantNotFound();
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.Name).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Name }).ToListAsync(ct);
        // The zone as the meter and the clock read it: the rooftop's own TimeZone setting, else the tenant's.
        var zones = await db.Set<TenantSetting>().AsNoTracking().Where(x => x.TenantId == tenantId && x.Key == SettingKeys.TimeZone)
            .Select(x => new { x.RooftopId, x.Value }).ToListAsync(ct);
        var tenantZone = zones.FirstOrDefault(z => z.RooftopId == null)?.Value;

        TenantFigures? figures;
        try
        {
            figures = await SummariseAsync(db, tenantId, live, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogSummaryFailed(Logger(loggers), tenantId, e.GetType().Name);
            figures = null;
        }

        // Final review C I1: like /api/me, the dealer page degrades instead of failing when the key-encryption key cannot be reached: the pending
        // administrators are answered by id with the placeholder name (the id query needs no key), and one Warning says so.
        var pendingIds = await PendingAdministratorIdsAsync(db, tenantId, ct);
        List<PendingAdministrator> pending;
        try
        {
            pending = await PendingAdministratorsAsync(db, people, pendingIds, ct);
        }
        catch (KeyEncryptionUnavailableException e)
        {
            LogPendingNamesUnavailable(Logger(loggers), tenantId, pendingIds.Count, e.GetType().Name);
            pending = [.. pendingIds.Select(id => new PersonName(id, PeopleDirectory.UnavailableName, false)).Order(PeopleDirectory.NamesOrder)
                .Select(p => new PendingAdministrator(p.Id, p.DisplayName))];
        }

        var row = Summary(new TenantRow(tenantId, tenant.Name, tenant.Status.ToString(),
            tenant.TrialEndsAt is { } end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : null, DateTime.SpecifyKind(tenant.CreatedAt, DateTimeKind.Utc)), figures);
        return TypedResults.Ok(new TenantDetail(row.Id, row.Name, row.Status, row.TrialEndsAt, row.CreatedAt, row.RooftopCount, row.Sms, row.Email,
            row.SummaryAvailable, rooftops.Select(r => new RooftopView(r.Id, r.Name, zones.FirstOrDefault(z => z.RooftopId == r.Id)?.Value ?? tenantZone)).ToList(),
            pending));
    }

    /// <summary>
    /// The <see cref="PendingAdministrator"/>s of <paramref name="tenantId"/>, in <see cref="PeopleDirectory.NamesOrder"/>, read on
    /// <paramref name="db"/> (bound to it: RLS): their ids from one query that reads no name or address, then only their names through the
    /// directory (nothing more when nobody is pending), so the page never decrypts the whole dealership for one or two names.
    /// </summary>
    internal static async Task<List<PendingAdministrator>> PendingAdministratorsAsync(
        PlatformDbContext db, PeopleDirectory people, Guid tenantId, CancellationToken ct) =>
        await PendingAdministratorsAsync(db, people, await PendingAdministratorIdsAsync(db, tenantId, ct), ct);

    /// <summary>The ids of the pending administrators: one query that reads no name or address and needs no key.</summary>
    private static async Task<List<Guid>> PendingAdministratorIdsAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var administrators = PeopleRoles.AdministratorIds(db, tenantId);
        return await db.Set<User>().AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.Status == UserStatus.Invited && u.IdentityProviderSubject == null && administrators.Contains(u.Id))
            .Select(u => u.Id)
            .ToListAsync(ct);
    }

    /// <exception cref="KeyEncryptionUnavailableException">The key-encryption key cannot be reached (the caller degrades).</exception>
    private static async Task<List<PendingAdministrator>> PendingAdministratorsAsync(
        PlatformDbContext db, PeopleDirectory people, List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return [];
        var names = await people.NamesOfAsync(db, ids, ct);
        return [.. names.Select(n => new PersonName(n.Key, n.Value, true)).Order(PeopleDirectory.NamesOrder)
            .Select(p => new PendingAdministrator(p.Id, p.DisplayName))];
    }

    private static async Task<IResult> UsageAsync(
        Guid tenantId, Guid? rooftopId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, UsageMeter meter,
        TimeProvider time, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();

        var now = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);
        if (rooftopId is { } r)
        {
            if (!await db.Set<Rooftop>().AsNoTracking().AnyAsync(x => x.Id == r && x.TenantId == tenantId, ct))
                return SettingsEndpoints.RooftopNotFound();
            return TypedResults.Ok(new List<RooftopUsage> { new(r, await AdminEndpoints.UsageViewsAsync(db, meter, tenantId, r, now, ct)) });
        }

        // Plan 7 Task 1: the same loop as the dealer's GET /api/admin/usage/stores (the tenant-level entry, then each rooftop by name).
        var result = (await AdminEndpoints.UsageByUnitAsync(db, meter, tenantId, now, ct)).Select(u => new RooftopUsage(u.RooftopId, u.Usage)).ToList();
        return TypedResults.Ok(result);
    }

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsTenantListEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} listed {Count} of {Total} tenants")]
    private static partial void LogListed(ILogger logger, string operatorId, int count, int total);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The dealer list summary of tenant {TenantId} could not be read ({ErrorType}); its row is shown without it")]
    private static partial void LogSummaryFailed(ILogger logger, Guid tenantId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The names of {Count} pending administrator(s) of tenant {TenantId} could not be read ({ErrorType}); the dealer page answered with the placeholder")]
    private static partial void LogPendingNamesUnavailable(ILogger logger, Guid tenantId, int count, string errorType);
}
