using System.Linq.Expressions;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// Who a campaign may reach (user decision U8): by default (<see cref="SettingKey"/> unset or <see cref="OwnStores"/>) the stores of the
/// user who schedules it; with <see cref="Group"/> every customer of the tenant. <see cref="AllRooftops"/> when that user holds
/// <c>campaign.manage</c> at every rooftop of the tenant (then customers without a primary rooftop are included too); otherwise the
/// customers whose <c>PrimaryRooftopId</c> is one of <see cref="RooftopIds"/>. ANDed into the compiled segment by the preview (with the
/// caller's permissions) and by the send job's audience snapshot (with the scope stored at schedule time), so both count the same people.
/// </summary>
public sealed record AudienceScope(bool AllRooftops, IReadOnlyList<Guid> RooftopIds)
{
    /// <summary>Nobody: a campaign whose scope was never stored (fail closed).</summary>
    public static readonly AudienceScope None = new(false, []);

    /// <summary>Tenant setting (tenant row only; a rooftop row is ignored) choosing how campaigns are scoped.</summary>
    public const string SettingKey = DealerPlatform.Settings.SettingKeys.CampaignAudienceScope;

    /// <summary><see cref="SettingKey"/> value (the default when unset): the scheduling user's own stores.</summary>
    public const string OwnStores = "OwnStores";

    /// <summary><see cref="SettingKey"/> value: every customer of the tenant, null primary rooftop included.</summary>
    public const string Group = "Group";

    private static int _unknownLogged;

    /// <summary>
    /// The scope for a user holding <c>campaign.manage</c> at <paramref name="allowedRooftops"/>, under the tenant's
    /// <see cref="SettingKey"/>: <see cref="Group"/> → every customer (<see cref="AllRooftops"/>); <see cref="OwnStores"/> or unset → the
    /// user's stores (all of them = <see cref="AllRooftops"/>). No API writes tenant settings today, so an unknown value cannot be refused
    /// at write time: it is treated as <see cref="OwnStores"/> (the narrower scope) and the key, never the value, is logged once.
    /// </summary>
    public static async Task<AudienceScope> ForAsync(
        PlatformDbContext db, IReadOnlySet<Guid> allowedRooftops, TenantSettingsSnapshot settings, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        var mode = settings.Setting(SettingKey)?.Trim();
        if (string.Equals(mode, Group, StringComparison.OrdinalIgnoreCase))
            return new AudienceScope(true, []);
        if (!string.IsNullOrEmpty(mode) && !string.Equals(mode, OwnStores, StringComparison.OrdinalIgnoreCase)
            && Interlocked.Exchange(ref _unknownLogged, 1) == 0)
            logger.LogWarning("Tenant setting {SettingKey} has an unknown value; treated as {Fallback}.", SettingKey, OwnStores);

        var rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        if (rooftops.Count > 0 && rooftops.All(allowedRooftops.Contains))
            return new AudienceScope(true, []);
        return new AudienceScope(false, [.. rooftops.Where(allowedRooftops.Contains).Order()]);
    }

    /// <summary>The scope stored on <paramref name="campaign"/> (<see cref="None"/> when none was stored).</summary>
    public static AudienceScope Of(Campaign campaign)
    {
        ArgumentNullException.ThrowIfNull(campaign);
        if (campaign.AudienceAllRooftops)
            return new AudienceScope(true, []);
        return campaign.AudienceRooftopIdsJson is { } json && JsonSerializer.Deserialize<List<Guid>>(json) is { } ids ? new AudienceScope(false, ids) : None;
    }

    /// <summary>Stores this scope on <paramref name="campaign"/>, set by <paramref name="userId"/>.</summary>
    public void StoreOn(Campaign campaign, Guid? userId)
    {
        ArgumentNullException.ThrowIfNull(campaign);
        campaign.AudienceAllRooftops = AllRooftops;
        campaign.AudienceRooftopIdsJson = AllRooftops ? null : JsonSerializer.Serialize(RooftopIds);
        campaign.AudienceScopedBy = userId;
    }

    /// <summary>The customers inside the scope.</summary>
    public Expression<Func<Customer, bool>> Predicate()
    {
        if (AllRooftops)
            return c => true;
        var ids = RooftopIds.ToList();
        return c => c.PrimaryRooftopId != null && ids.Contains(c.PrimaryRooftopId.Value);
    }
}
