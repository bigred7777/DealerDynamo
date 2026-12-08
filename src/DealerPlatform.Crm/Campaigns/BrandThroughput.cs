using System.Text.Json;
using System.Text.Json.Nodes;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// The 10DLC campaign throughput that paces SMS campaigns (Plan 4 Task 14, spec 7.1 "Pacing", 7.9 "Campaign pacing"). There is one campaign per
/// brand unit (<c>sms.campaignPerRooftop</c> is deferred), and its throughput lives in the unit's <c>SmsBrand/campaign</c> step's
/// <see cref="MessagingOnboarding.ConfigJson"/> as <see cref="ConfigMember"/>. Two writers set it: the onboarding reconciler, from Twilio's MPS
/// (× 60, rounded down; <see cref="PerMinuteFromCampaign"/>), and an operator (<c>PUT /ops/tenants/{id}/onboarding/sms/campaign/throughput</c>).
/// <list type="bullet">
/// <item>Not set: <see cref="Default"/> (60 per minute).</item>
/// <item>Set but unusable (not JSON, not an object, not a whole number, outside <see cref="Min"/>..<see cref="Max"/>): <see cref="Default"/>, with a
/// Warning naming the tenant and the step row only. A bad value can never raise the rate above 60.</item>
/// <item>A rooftop's brand unit is resolved as the sending gate resolves it: the rooftop's own once its <c>SmsBrand/business-profile</c> is Done
/// (a separate EIN; <see cref="OnboardingService.IsOwnBrandUnit"/>), else the group's.</item>
/// <item>Several rooftops (ruling 1): the <b>minimum</b> throughput of their brand units, the conservative choice.</item>
/// </list>
/// </summary>
public static partial class BrandThroughput
{
    /// <summary>The ConfigJson member holding the throughput, in messages per minute.</summary>
    public const string ConfigMember = "throughputPerMinute";

    /// <summary>
    /// Fix round 1 (M3): the ConfigJson member naming who set the throughput, <see cref="SourceOperator"/> or <see cref="SourceTwilio"/>. The
    /// operator's value wins: Twilio's (the reconciler, provisioning) never replaces it.
    /// </summary>
    public const string SourceMember = "throughputSource";

    public const string SourceOperator = "operator";

    public const string SourceTwilio = "twilio";

    /// <summary>The rate when no source has set one (ruling 2).</summary>
    public const int Default = 60;

    public const int Min = 1;

    /// <summary>The highest throughput stored or accepted (the operator endpoint's bound; Twilio's MPS × 60 is capped to it).</summary>
    public const int Max = 6000;

    /// <summary>
    /// The throughput stored in <paramref name="configJson"/>: null when nothing is stored (null, blank, or an object without
    /// <see cref="ConfigMember"/>, or with a JSON null). <paramref name="invalid"/> is true when something is stored but unusable; the result is
    /// then null too. Never throws.
    /// </summary>
    public static int? Read(string? configJson, out bool invalid)
    {
        invalid = false;
        if (string.IsNullOrWhiteSpace(configJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                invalid = true;
                return null;
            }
            if (!root.TryGetProperty(ConfigMember, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var perMinute) && perMinute is >= Min and <= Max)
                return perMinute;
            invalid = true;
            return null;
        }
        catch (JsonException)
        {
            invalid = true;
            return null;
        }
    }

    /// <summary>The stored <see cref="SourceMember"/>, or null (none, or unreadable). Never throws.</summary>
    public static string? SourceOf(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(SourceMember, out var source)
                   && source.ValueKind == JsonValueKind.String
                ? source.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="configJson"/> with <see cref="ConfigMember"/> set to <paramref name="perMinute"/> and, when given, <see cref="SourceMember"/>
    /// set to <paramref name="source"/>; other members kept. Stored JSON that is not an object is replaced by a new object.
    /// </summary>
    public static string With(string? configJson, int perMinute, string? source = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(perMinute, Min);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perMinute, Max);
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(configJson) ? new JsonObject() : JsonNode.Parse(configJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            root = new JsonObject();
        }
        root[ConfigMember] = perMinute;
        if (source is not null)
            root[SourceMember] = source;
        return root.ToJsonString();
    }

    /// <summary>
    /// The throughput a Twilio campaign (UsAppToPerson) body reports, in messages per minute: its MPS × 60, rounded down, capped at
    /// <see cref="Max"/>, at least <see cref="Min"/>. The MPS is a top-level <c>mps</c>, else the lowest <c>mps</c> among the carriers of
    /// <c>rate_limits</c> (Twilio documents <c>{"att": {"mps": 600, "msg_class": "A"}, "tmobile": {"brand_tier": "TOP"}}</c>; the lowest is the
    /// conservative reading). Null when the body has no positive MPS.
    /// </summary>
    public static int? PerMinuteFromCampaign(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return null;
        decimal? mps = null;
        if (body.TryGetProperty("mps", out var top))
            mps = Positive(top);
        if (mps is null && body.TryGetProperty("rate_limits", out var limits) && limits.ValueKind == JsonValueKind.Object)
        {
            foreach (var carrier in limits.EnumerateObject())
            {
                if (carrier.Value.ValueKind == JsonValueKind.Object && carrier.Value.TryGetProperty("mps", out var value) && Positive(value) is { } m)
                    mps = mps is { } current ? Math.Min(current, m) : m;
            }
        }
        if (mps is not { } found)
            return null;
        var perMinute = Math.Floor(found * 60m);
        return perMinute >= Max ? Max : (int)Math.Max(Min, perMinute);
    }

    private static decimal? Positive(JsonElement value)
    {
        decimal parsed;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out parsed))
            return parsed > 0 ? parsed : null;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out parsed))
            return parsed > 0 ? parsed : null;
        return null;
    }

    /// <summary>
    /// The SmsBrand rows of the context's tenant, loaded once, to answer <see cref="Map.For"/> for any set of rooftops. Reads through the caller's
    /// context (RLS keeps other tenants out).
    /// </summary>
    public static async Task<Map> LoadAsync(PlatformDbContext db, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Brand throughput needs a tenant context.");
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.TenantId == tenantId && o.Track == OnboardingTrack.SmsBrand
                        && (o.Step == OnboardingSteps.BusinessProfile || o.Step == OnboardingSteps.Campaign))
            .ToListAsync(ct);
        return new Map(tenantId, rows, logger);
    }

    /// <summary>The tenant's brand units and their throughputs (see <see cref="LoadAsync"/>).</summary>
    public sealed class Map
    {
        private readonly Guid _tenantId;
        private readonly List<MessagingOnboarding> _rows;
        private readonly ILogger _logger;
        private readonly HashSet<Guid> _warned = [];

        internal Map(Guid tenantId, List<MessagingOnboarding> rows, ILogger logger)
        {
            _tenantId = tenantId;
            _rows = rows;
            _logger = logger;
        }

        /// <summary>
        /// Fix round 1 (I1): the unit's part of the pacing lock name: <c>group</c> for the group's unit, else the rooftop id (<c>N</c> format).
        /// Ordinal order of these keys is the lock order.
        /// </summary>
        public static string UnitKey(Guid? unit) => unit is { } r ? r.ToString("N") : "group";

        /// <summary>The brand unit of <paramref name="rooftopId"/>: itself once its business profile is Done, else the group (null).</summary>
        public Guid? UnitOf(Guid rooftopId) => OnboardingService.IsOwnBrandUnit(_rows.Where(o => o.RooftopId == rooftopId)) ? rooftopId : null;

        /// <summary>The throughput of one brand unit (null = the group's).</summary>
        public int OfUnit(Guid? unit)
        {
            var row = _rows.FirstOrDefault(o => o.RooftopId == unit && o.Step == OnboardingSteps.Campaign);
            if (row is null)
                return Default;
            var value = Read(row.ConfigJson, out var invalid);
            if (invalid && _warned.Add(row.Id))
                LogInvalid(_logger, _tenantId, row.Id, Default);
            return value ?? Default;
        }

        /// <summary>The minimum throughput across the brand units of <paramref name="rooftops"/> (ruling 1); <see cref="Default"/> for none.</summary>
        public int For(IEnumerable<Guid> rooftops)
        {
            ArgumentNullException.ThrowIfNull(rooftops);
            var units = rooftops.Select(UnitOf).Distinct().ToList();
            return units.Count == 0 ? Default : units.Min(OfUnit);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Tenant {TenantId}: SmsBrand campaign step {StepId} holds an unusable throughputPerMinute; pacing at the default {Default} per minute.")]
    private static partial void LogInvalid(ILogger logger, Guid tenantId, Guid stepId, int @default);
}
