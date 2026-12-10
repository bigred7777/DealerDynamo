using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Platform;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Settings;

/// <summary>
/// The one write path for <c>platform.TenantSetting</c> (spec 7.5), and the effective-value read.
/// <para>
/// <b>Writes</b> (<see cref="SetAsync(PlatformDbContext, Guid, Guid?, string, string, EditableBy, string?, SettingPrecondition?, CancellationToken, AuditActor?)"/>),
/// checked in this order: the key is in the catalog (<see cref="SettingWriteResult.UnknownKey"/>); the actor's tier reaches the
/// definition's (<see cref="SettingWriteResult.NotEditable"/>); the rooftop matches the scope (<see cref="SettingWriteResult.WrongScope"/>);
/// an operator gave a reason (<see cref="SettingWriteResult.ReasonRequired"/>) of at most 500 characters
/// (<see cref="SettingWriteResult.InvalidReason"/>); the rooftop exists in the tenant; the value has the
/// type and passes the validator (<see cref="SettingWriteResult.Invalid"/>), and a tenant-level quiet-hours value leaves every
/// rooftop that overrides only the other quiet-hours key a valid window (<see cref="SettingWriteResult.Invalid"/>); then, for a checked write, the row version. The row is
/// inserted or updated on the given context inside a <see cref="AuditActorExtensions.BeginAuditActor"/> scope (tier and reason; the
/// previous actor is restored afterwards), so the
/// IAudited row the audit interceptor writes carries both. When the save committed (no transaction open on the context), the tenant's
/// settings cache is invalidated; inside the caller's transaction the caller invalidates after its commit
/// (<see cref="InvalidateAsync"/>), so no reader can re-cache the old value between the invalidation and the commit.
/// </para>
/// <para>
/// <b>Reads</b> (<see cref="GetEffectiveAsync(Guid, Guid?, EditableBy, CancellationToken)"/>) go through <see cref="ITenantSettingsCache"/>,
/// as the Plan 3 readers do: for each catalog key, the rooftop row (scope Rooftop or Both), then the tenant row (scope Tenant or Both),
/// then the default; then the entitlement clamp (Task 4): a key in <see cref="EffectiveSettings.BoolClamps"/> that is on while its
/// entitlement is off (as of the app clock's now, <see cref="EntitlementService"/>) reads <c>false</c> with source
/// <see cref="SettingSources.EntitlementClamped"/>. Entitlements are read from SQL (not cached), and only when a clamped key is asked for.
/// Validators get the real entitlement values through <see cref="EffectiveContext.Entitlement"/>.
/// </para>
/// Stateless; a singleton.
/// </summary>
public sealed partial class SettingsService(ITenantSettingsCache cache, EntitlementService entitlements, ILogger<SettingsService> logger)
{
    /// <summary>An unchecked write (no row-version check): for internal callers that hold no ETag. See the type remarks.</summary>
    public Task<SettingWriteResult> SetAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, string value, EditableBy actorTier, string? reason, CancellationToken ct) =>
        SetAsync(db, tenantId, rooftopId, key, value, actorTier, reason, null, ct);

    /// <summary>
    /// A write; with <paramref name="precondition"/>, a checked one (HTTP If-Match): an existing row needs the caller's version
    /// (<see cref="SettingWriteResult.PreconditionRequired"/> without it, <see cref="SettingWriteResult.PreconditionFailed"/> when stale);
    /// a missing row is created without one. With <paramref name="auditAs"/> (Plan 5 Task 6: an operator writing as the dealer under an
    /// impersonation session), the audit row carries that actor instead of the one derived from <paramref name="actorTier"/> and
    /// <paramref name="reason"/>; what may be written is still decided by <paramref name="actorTier"/>. See the type remarks.
    /// </summary>
    public async Task<SettingWriteResult> SetAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, string value, EditableBy actorTier, string? reason,
        SettingPrecondition? precondition, CancellationToken ct, AuditActor? auditAs = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        if (db.Tenant.TenantId != tenantId || tenantId == Guid.Empty)
            throw new InvalidOperationException("The context is not bound to the tenant being written.");

        if (!SettingsCatalog.All.TryGetValue(key, out var definition))
            return new SettingWriteResult.UnknownKey();
        if (actorTier < definition.EditableBy)
            return new SettingWriteResult.NotEditable();
        if ((rooftopId is null && definition.Scope == SettingScope.Rooftop) || (rooftopId is not null && definition.Scope == SettingScope.Tenant))
            return new SettingWriteResult.WrongScope();
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (actorTier == EditableBy.Operator && reason is null)
            return new SettingWriteResult.ReasonRequired();
        if (reason?.Length > AuditActor.MaxReasonLength)
            return new SettingWriteResult.InvalidReason($"At most {AuditActor.MaxReasonLength} characters.");
        if (rooftopId is { } rooftop && !await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftop, ct))
            return new SettingWriteResult.RooftopNotFound();

        if (SettingsCatalog.Normalize(definition, value, out var normalized) is { } typeError)
            return new SettingWriteResult.Invalid(typeError);

        // This tenant's rows at the tenant level and at the rooftop being written (RLS: the tenant's rows only).
        var rows = await db.Set<TenantSetting>().Where(s => s.TenantId == tenantId && (s.RooftopId == null || s.RooftopId == rooftopId)).ToListAsync(ct);
        var target = rows.SingleOrDefault(s => s.Key == key && s.RooftopId == rooftopId);
        var context = await BuildContextAsync(db, tenantId, rooftopId, rows, ct);
        if (definition.Validate?.Invoke(normalized, context) is { } invalid)
            return new SettingWriteResult.Invalid(invalid);
        if (rooftopId is null && key is SettingKeys.QuietHoursStart or SettingKeys.QuietHoursEnd
            && await RooftopWindowConflictAsync(db, tenantId, key, normalized, ct) is { } conflict)
            return new SettingWriteResult.Invalid(conflict);

        if (precondition is not null)
        {
            if (target is null && precondition.IfMatch is not null)
                return new SettingWriteResult.PreconditionFailed();
            if (target is not null && precondition.IfMatch is null)
                return new SettingWriteResult.PreconditionRequired();
            if (target is not null && !target.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
                return new SettingWriteResult.PreconditionFailed();
        }

        var created = target is null;
        if (target is null)
        {
            target = new TenantSetting { Id = Guid.NewGuid(), TenantId = tenantId, RooftopId = rooftopId, Key = key, Value = normalized };
            db.Add(target);
        }
        else
        {
            target.Value = normalized;
            // The database re-checks the version: a write between our read and this save fails here.
            if (precondition?.IfMatch is { } version)
                db.Entry(target).Property(s => s.RowVersion).OriginalValue = version;
        }

        using var actor = db.BeginAuditActor(auditAs ?? new AuditActor(actorTier.ToString(), reason));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(target).State = EntityState.Detached;
            return new SettingWriteResult.PreconditionFailed();
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Someone created the row between our read and our insert.
            db.Entry(target).State = EntityState.Detached;
            return new SettingWriteResult.PreconditionFailed();
        }

        if (db.Database.CurrentTransaction is null)
            await InvalidateAsync(tenantId);
        return new SettingWriteResult.Ok(target.Id, target.RowVersion, created);
    }

    /// <summary>
    /// Removes <paramref name="rooftopId"/>'s own value for <paramref name="key"/> (staff console Task 12), so the store follows the group value
    /// or the default again. Always a checked write: the store row's version is required. Checked in this order: the key is in the catalog
    /// (<see cref="SettingWriteResult.UnknownKey"/>); the actor's tier reaches the definition's (<see cref="SettingWriteResult.NotEditable"/>);
    /// the key can be set per store (<see cref="SettingWriteResult.WrongScope"/> for a Tenant-scope key); a reason, when the actor is an
    /// operator (<see cref="SettingWriteResult.ReasonRequired"/>, <see cref="SettingWriteResult.InvalidReason"/>); the rooftop exists; the
    /// store has a row (<see cref="SettingWriteResult.NotFound"/>); its version (<see cref="SettingWriteResult.PreconditionRequired"/>,
    /// <see cref="SettingWriteResult.PreconditionFailed"/>); then the value the store falls back to must pass the definition's validator with
    /// the store's other values (the quiet-hours window: a store that keeps its own end must stay after the group start)
    /// (<see cref="SettingWriteResult.Invalid"/>). The delete is audited like a write (a Delete row carrying the old value, with tier and
    /// reason); the cache is invalidated as for <see cref="SetAsync(PlatformDbContext, Guid, Guid?, string, string, EditableBy, string?, SettingPrecondition?, CancellationToken, AuditActor?)"/>.
    /// </summary>
    public async Task<SettingWriteResult> ClearAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, string key, EditableBy actorTier, string? reason, SettingPrecondition precondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(precondition);
        if (db.Tenant.TenantId != tenantId || tenantId == Guid.Empty)
            throw new InvalidOperationException("The context is not bound to the tenant being written.");

        if (!SettingsCatalog.All.TryGetValue(key, out var definition))
            return new SettingWriteResult.UnknownKey();
        if (actorTier < definition.EditableBy)
            return new SettingWriteResult.NotEditable();
        if (definition.Scope == SettingScope.Tenant)
            return new SettingWriteResult.WrongScope();
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (actorTier == EditableBy.Operator && reason is null)
            return new SettingWriteResult.ReasonRequired();
        if (reason?.Length > AuditActor.MaxReasonLength)
            return new SettingWriteResult.InvalidReason($"At most {AuditActor.MaxReasonLength} characters.");
        if (!await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftopId, ct))
            return new SettingWriteResult.RooftopNotFound();

        var rows = await db.Set<TenantSetting>().Where(s => s.TenantId == tenantId && (s.RooftopId == null || s.RooftopId == rooftopId)).ToListAsync(ct);
        var target = rows.SingleOrDefault(s => s.Key == key && s.RooftopId == rooftopId);
        if (target is null)
            return new SettingWriteResult.NotFound();
        if (precondition.IfMatch is null)
            return new SettingWriteResult.PreconditionRequired();
        if (!target.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
            return new SettingWriteResult.PreconditionFailed();

        // The value the store will follow, checked as a write of it at the store would be, against the store's other values without this row.
        var remaining = rows.Where(s => !ReferenceEquals(s, target)).ToList();
        // The type check runs for every key (a group row written outside this service could hold a value of the wrong type); the
        // validator, where the key has one, then sees the normalised value.
        var (fallback, _) = Resolve(key, rooftopId, remaining);
        if (fallback is not null)
        {
            if (SettingsCatalog.Normalize(definition, fallback, out var normalized) is not null)
                return new SettingWriteResult.Invalid("The value this store would follow is not valid; change the group value first.");
            if (definition.Validate is { } validate
                && validate(normalized, await BuildContextAsync(db, tenantId, rooftopId, remaining, ct)) is { } invalid)
                return new SettingWriteResult.Invalid(invalid);
        }

        db.Entry(target).Property(s => s.RowVersion).OriginalValue = precondition.IfMatch;
        db.Remove(target);
        using var actor = db.BeginAuditActor(new AuditActor(actorTier.ToString(), reason));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(target).State = EntityState.Detached;
            return new SettingWriteResult.PreconditionFailed();
        }

        if (db.Database.CurrentTransaction is null)
            await InvalidateAsync(tenantId);
        return new SettingWriteResult.Cleared(target.Id);
    }

    /// <summary>
    /// What a validator sees for a write at <paramref name="rooftopId"/> on <paramref name="db"/>: the stored values at that level and the
    /// effective entitlements now.
    /// </summary>
    internal async Task<EffectiveContext> ContextAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        var rows = await db.Set<TenantSetting>().AsNoTracking().Where(s => s.TenantId == tenantId && (s.RooftopId == null || s.RooftopId == rooftopId)).ToListAsync(ct);
        return await BuildContextAsync(db, tenantId, rooftopId, rows, ct);
    }

    private async Task<EffectiveContext> BuildContextAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, IReadOnlyList<TenantSetting> rows, CancellationToken ct)
    {
        var entitled = await EntitlementService.ResolveAsync(db, tenantId, rooftopId, EntitlementCatalog.All.Keys.ToList(), entitlements.UtcNow, ct);
        return new EffectiveContext(tenantId, rooftopId, key => entitled.TryGetValue(key, out var v) ? v : null, other => Resolve(other, rooftopId, rows).Value);
    }

    /// <summary>
    /// Drops the tenant's cached settings everywhere (the existing <see cref="ITenantSettingsCache.InvalidateAsync"/> mechanism). A
    /// failure (Redis down) is logged, not thrown: the write is committed and the cache TTLs (30 s + 30 s) bound staleness.
    /// </summary>
    public async Task InvalidateAsync(Guid tenantId)
    {
        try
        {
            await cache.InvalidateAsync(tenantId, CancellationToken.None);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogInvalidationFailed(logger, e, tenantId);
        }
    }

    /// <summary>The effective settings for a Dealer caller. See the type remarks.</summary>
    public Task<IReadOnlyList<EffectiveSetting>> GetEffectiveAsync(Guid tenantId, Guid? rooftopId, CancellationToken ct) =>
        GetEffectiveAsync(tenantId, rooftopId, EditableBy.Dealer, ct);

    /// <summary>
    /// Every catalog key's effective value at <paramref name="rooftopId"/> (null: the tenant level), in catalog order.
    /// <see cref="EffectiveSetting.EditableByCaller"/> is whether <paramref name="callerTier"/> reaches the key's tier AND the key can be
    /// set at the level asked for (a Rooftop-scope key needs a rooftop; a Tenant-scope key is not set at one).
    /// </summary>
    public Task<IReadOnlyList<EffectiveSetting>> GetEffectiveAsync(Guid tenantId, Guid? rooftopId, EditableBy callerTier, CancellationToken ct) =>
        EffectiveAsync(tenantId, rooftopId, callerTier, SettingsCatalog.Definitions, ct);

    /// <summary>One catalog key's effective value at <paramref name="rooftopId"/>, for a Dealer caller (see the type remarks).</summary>
    /// <exception cref="KeyNotFoundException">The key is not in the catalog.</exception>
    public async Task<EffectiveSetting> GetEffectiveAsync(Guid tenantId, Guid? rooftopId, string key, CancellationToken ct)
    {
        if (!SettingsCatalog.All.TryGetValue(key, out var definition))
            throw new KeyNotFoundException($"Unknown setting '{key}'.");
        return (await EffectiveAsync(tenantId, rooftopId, EditableBy.Dealer, [definition], ct))[0];
    }

    private async Task<IReadOnlyList<EffectiveSetting>> EffectiveAsync(
        Guid tenantId, Guid? rooftopId, EditableBy callerTier, IReadOnlyList<SettingDefinition> definitions, CancellationToken ct)
    {
        var snapshot = await cache.GetAsync(tenantId, ct);
        IReadOnlyDictionary<string, string>? own = null;
        if (rooftopId is { } r && snapshot.RooftopSettings is { } overrides)
            overrides.TryGetValue(r, out own);

        var clampKeys = definitions.Where(d => EffectiveSettings.BoolClamps.ContainsKey(d.Key)).Select(d => EffectiveSettings.BoolClamps[d.Key]).ToList();
        IReadOnlyDictionary<string, string> entitled = clampKeys.Count == 0
            ? new Dictionary<string, string>()
            : await entitlements.GetManyAsync(tenantId, rooftopId, clampKeys, entitlements.UtcNow, ct);

        var result = new List<EffectiveSetting>(definitions.Count);
        foreach (var d in definitions)
        {
            var (value, source) = Unclamped(d, snapshot, own);
            if (EffectiveSettings.BoolClamps.TryGetValue(d.Key, out var entitlementKey) && entitled.GetValueOrDefault(entitlementKey) != "true" && value != "false")
                (value, source) = ("false", SettingSources.EntitlementClamped);
            result.Add(new EffectiveSetting(d.Key, value, source, callerTier >= d.EditableBy && FitsLevel(d.Scope, rooftopId)));
        }
        return result;
    }

    /// <summary>
    /// The sending gate's view of a channel switch (Plan 4 Task 6): whether the contract includes the channel (as of the app clock's now,
    /// read on <paramref name="db"/>, the caller's context bound to <paramref name="tenantId"/>), then whether the dealer's switch is on.
    /// Unlike <see cref="GetEffectiveAsync(Guid, Guid?, string, CancellationToken)"/>, which reads <c>false</c> for both, it tells the two apart.
    /// </summary>
    internal async Task<ChannelGate> ChannelGateAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string enabledKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!EffectiveSettings.BoolClamps.TryGetValue(enabledKey, out var entitlementKey) || !SettingsCatalog.All.TryGetValue(enabledKey, out var definition))
            throw new KeyNotFoundException($"'{enabledKey}' is not a channel switch.");
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");
        var entitled = await EntitlementService.ResolveAsync(db, tenantId, rooftopId, [entitlementKey], entitlements.UtcNow, ct);
        if (entitled.GetValueOrDefault(entitlementKey) != "true")
            return ChannelGate.NotEntitled;
        var snapshot = await cache.GetAsync(tenantId, ct);
        IReadOnlyDictionary<string, string>? own = null;
        if (rooftopId is { } r && snapshot.RooftopSettings is { } overrides)
            overrides.TryGetValue(r, out own);
        return Unclamped(definition, snapshot, own).Value == "true" ? ChannelGate.Open : ChannelGate.SwitchedOff;
    }

    /// <summary>The rooftop row (scope permitting), the tenant row (scope permitting), then the default, before any entitlement clamp.</summary>
    private static (string? Value, string Source) Unclamped(SettingDefinition d, TenantSettingsSnapshot snapshot, IReadOnlyDictionary<string, string>? own)
    {
        if (d.Scope != SettingScope.Tenant && own is not null && own.TryGetValue(d.Key, out var rooftopValue))
            return (rooftopValue, SettingSources.Rooftop);
        if (d.Scope != SettingScope.Rooftop && snapshot.Settings.TryGetValue(d.Key, out var tenantValue))
            return (tenantValue, SettingSources.Tenant);
        return (d.Default, SettingSources.Default);
    }

    private static bool FitsLevel(SettingScope scope, Guid? rooftopId) =>
        rooftopId is null ? scope != SettingScope.Rooftop : scope != SettingScope.Tenant;

    /// <summary>
    /// A tenant-level quiet-hours value is inherited by every rooftop that does not override that key. A rooftop that overrides only
    /// the OTHER key gets this tenant value paired with its own: that window must stay non-empty and inside 08:00-21:00. A rooftop that
    /// overrides both keys does not inherit it and is unaffected. Returns an error naming the rooftops (by name: business data, not
    /// personal data), or null. A rooftop value that does not parse is skipped: its reader already falls back to the default window.
    /// </summary>
    private static async Task<string?> RooftopWindowConflictAsync(PlatformDbContext db, Guid tenantId, string key, string value, CancellationToken ct)
    {
        var otherKey = key == SettingKeys.QuietHoursStart ? SettingKeys.QuietHoursEnd : SettingKeys.QuietHoursStart;
        var overrides = await db.Set<TenantSetting>().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.RooftopId != null && (s.Key == SettingKeys.QuietHoursStart || s.Key == SettingKeys.QuietHoursEnd))
            .Select(s => new { RooftopId = s.RooftopId!.Value, s.Key, s.Value })
            .ToListAsync(ct);
        var mine = SettingsCatalog.ParseTime(value)!.Value;
        var conflicting = overrides
            .GroupBy(o => o.RooftopId)
            .Where(g => g.All(o => o.Key == otherKey)) // overrides only the other key
            .Where(g => SettingsCatalog.ParseTime(g.Single().Value) is { } theirs
                        && !WindowValid(key == SettingKeys.QuietHoursStart ? (mine, theirs) : (theirs, mine)))
            .Select(g => g.Key)
            .ToList();
        if (conflicting.Count == 0)
            return null;
        var names = await db.Set<Rooftop>().AsNoTracking().Where(r => conflicting.Contains(r.Id)).OrderBy(r => r.Name)
            .Select(r => r.Name).ToListAsync(ct);
        return $"Rooftop {string.Join(", ", names)} overrides only {otherKey}; this tenant {key} would leave its quiet-hours window empty "
               + $"or outside {SettingsCatalog.QuietHoursEarliest:HH\\:mm}-{SettingsCatalog.QuietHoursLatest:HH\\:mm}. Change that rooftop's {otherKey} first.";

        static bool WindowValid((TimeOnly Start, TimeOnly End) w) =>
            w.Start >= SettingsCatalog.QuietHoursEarliest && w.End <= SettingsCatalog.QuietHoursLatest && w.Start < w.End;
    }

    /// <summary>Rooftop row (scope permitting), tenant row (scope permitting), then default, over rows already loaded.</summary>
    private static (string? Value, string Source) Resolve(string key, Guid? rooftopId, IReadOnlyList<TenantSetting> rows)
    {
        if (!SettingsCatalog.All.TryGetValue(key, out var d))
            return (null, SettingSources.Default);
        if (rooftopId is not null && d.Scope != SettingScope.Tenant && rows.FirstOrDefault(s => s.Key == key && s.RooftopId == rooftopId) is { } own)
            return (own.Value, SettingSources.Rooftop);
        if (d.Scope != SettingScope.Rooftop && rows.FirstOrDefault(s => s.Key == key && s.RooftopId == null) is { } tenant)
            return (tenant.Value, SettingSources.Tenant);
        return (d.Default, SettingSources.Default);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not invalidate the cached settings of tenant {TenantId}; they refresh within 60 s")]
    private static partial void LogInvalidationFailed(ILogger logger, Exception exception, Guid tenantId);
}
