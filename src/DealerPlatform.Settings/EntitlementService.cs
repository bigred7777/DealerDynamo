using System.Data.Common;
using System.Globalization;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Settings;

/// <summary>Optimistic concurrency for a checked end (HTTP If-Match): <see cref="IfMatch"/> is the row version the caller last read.</summary>
public sealed record EntitlementPrecondition(byte[]? IfMatch);

/// <summary>
/// Contract entitlements (<c>platform.TenantEntitlement</c>; Plan 4 Task 4, spec 7.5/7.9): resolution as of an instant, and the
/// operator-only writes.
/// <para>
/// <b>Resolution</b> (<see cref="GetAsync"/>): for a key at an instant, the rooftop's row whose half-open period [from, to) contains it,
/// then the tenant row's, then the <see cref="EntitlementCatalog"/> default. "Now" is the host's <see cref="TimeProvider"/>
/// (<see cref="UtcNow"/>). Reads go to SQL as the tenant (RLS) on a new dp_app context: dp_app may read the table, never write it.
/// </para>
/// <para>
/// <b>Writes</b> take a context the caller opened on the platform login (dp_platform: the ops endpoints); on a dp_app context the
/// database refuses them (permission denied: the manifest gives dp_app SELECT only). <see cref="GrantAsync"/> checks the key, the
/// value's type, the period, the contract reference and the reason, then, under an exclusive app lock on (tenant, key) inside a
/// transaction (the caller's, or its own), that no period of the same tenant, level and key intersects the new one; empty periods (an
/// entitlement ended at its start) intersect nothing. <see cref="EndAsync(PlatformDbContext, Guid, DateTime, string, CancellationToken)"/>
/// only shortens: the end is not before the start nor after the current end. Nothing is deleted. Both save inside
/// <see cref="AuditActorExtensions.BeginAuditActor"/> (tier, reason), so the IAudited rows carry them. Instants are taken as UTC (an
/// unspecified kind is UTC; local is converted) and truncated to the millisecond, the column precision.
/// </para>
/// Stateless; a singleton.
/// </summary>
public sealed class EntitlementService(Func<Guid, PlatformDbContext> contexts, TimeProvider time)
{
    /// <summary>The app clock's now, as stored (UTC, milliseconds).</summary>
    public DateTime UtcNow => ToUtc(time.GetUtcNow().UtcDateTime);

    /// <summary>The effective value of <paramref name="key"/> at <paramref name="rooftopId"/> (null: tenant level) as of <paramref name="asOfUtc"/>.</summary>
    /// <exception cref="KeyNotFoundException">The key is not in <see cref="EntitlementCatalog"/>.</exception>
    public async Task<string> GetAsync(Guid tenantId, Guid? rooftopId, string key, DateTime asOfUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!EntitlementCatalog.All.ContainsKey(key))
            throw new KeyNotFoundException($"Unknown entitlement '{key}'.");
        return (await GetManyAsync(tenantId, rooftopId, [key], asOfUtc, ct))[key];
    }

    /// <summary>The effective values of <paramref name="keys"/> (catalog keys; others are ignored) in one read.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetManyAsync(
        Guid tenantId, Guid? rooftopId, IReadOnlyCollection<string> keys, DateTime asOfUtc, CancellationToken ct)
    {
        await using var db = contexts(tenantId);
        return await ResolveAsync(db, tenantId, rooftopId, keys, asOfUtc, ct);
    }

    /// <summary>
    /// The allowance terms of <paramref name="channelIsSms"/>'s channel at <paramref name="rooftopId"/> (null: tenant level) as of
    /// <paramref name="asOfUtc"/>, read on the caller's context (bound to <paramref name="tenantId"/>), so a send sees them in its own
    /// transaction (Plan 4 Task 7): <c>sms.included</c> / <c>email.included</c>, <c>sms.monthlyAllowance</c> /
    /// <c>email.monthlyAllowance</c> and <c>allowance.blockEssential</c>.
    /// </summary>
    public static async Task<AllowanceTerms> AllowanceAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, bool channelIsSms, DateTime asOfUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");
        var includedKey = channelIsSms ? EntitlementKeys.SmsIncluded : EntitlementKeys.EmailIncluded;
        var allowanceKey = channelIsSms ? EntitlementKeys.SmsMonthlyAllowance : EntitlementKeys.EmailMonthlyAllowance;
        var values = await ResolveAsync(db, tenantId, rooftopId, [includedKey, allowanceKey, EntitlementKeys.AllowanceBlockEssential], asOfUtc, ct);
        return new AllowanceTerms(
            values[includedKey] == "true",
            int.Parse(values[allowanceKey], NumberStyles.None, CultureInfo.InvariantCulture),
            values[EntitlementKeys.AllowanceBlockEssential] == "true");
    }

    /// <summary>
    /// Whether the Bool entitlement <paramref name="key"/> is effective (<c>true</c>) at <paramref name="rooftopId"/> (null: tenant level) as
    /// of <paramref name="asOfUtc"/>, read on the caller's context (bound to <paramref name="tenantId"/>), so a send sees it in its own
    /// transaction (Plan 4 Task 8: <c>sms.allowThirdPartyLeadConsent</c>).
    /// </summary>
    /// <exception cref="KeyNotFoundException">The key is not a Bool entitlement of <see cref="EntitlementCatalog"/>.</exception>
    public static async Task<bool> IsEnabledAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, DateTime asOfUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");
        if (key is null || !EntitlementCatalog.All.TryGetValue(key, out var definition) || definition.Type != EntitlementType.Bool)
            throw new KeyNotFoundException($"'{key}' is not a Bool entitlement.");
        return (await ResolveAsync(db, tenantId, rooftopId, [key], asOfUtc, ct))[key] == "true";
    }

    /// <summary>
    /// The effective value of <paramref name="key"/> at <paramref name="rooftopId"/> (null: tenant level) as of <paramref name="asOfUtc"/>, read on
    /// the caller's context (bound to <paramref name="tenantId"/>), so a check and the write it guards share one transaction (Plan 4 Task 12:
    /// <c>sms.numbersPerRooftop</c>, <c>sms.separateSubaccount</c>).
    /// </summary>
    /// <exception cref="KeyNotFoundException">The key is not in <see cref="EntitlementCatalog"/>.</exception>
    public static async Task<string> ValueAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, DateTime asOfUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");
        if (key is null || !EntitlementCatalog.All.ContainsKey(key))
            throw new KeyNotFoundException($"Unknown entitlement '{key}'.");
        return (await ResolveAsync(db, tenantId, rooftopId, [key], asOfUtc, ct))[key];
    }

    /// <summary>As <see cref="GetManyAsync"/>, on the caller's context (bound to <paramref name="tenantId"/>).</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, IReadOnlyCollection<string> keys, DateTime asOfUtc, CancellationToken ct)
    {
        var wanted = keys.Where(EntitlementCatalog.All.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (wanted.Count == 0)
            return result;

        var asOf = ToUtc(asOfUtc);
        var rows = await db.Set<TenantEntitlement>().AsNoTracking()
            .Where(e => e.TenantId == tenantId && wanted.Contains(e.Key) && (e.RooftopId == null || e.RooftopId == rooftopId)
                        && e.EffectiveFrom <= asOf && (e.EffectiveTo == null || e.EffectiveTo > asOf))
            .Select(e => new { e.Key, e.RooftopId, e.Value, e.EffectiveFrom })
            .ToListAsync(ct);
        foreach (var key in wanted)
        {
            var candidates = rows.Where(r => r.Key == key).OrderByDescending(r => r.EffectiveFrom).ToList();
            var own = rooftopId is null ? null : candidates.FirstOrDefault(r => r.RooftopId == rooftopId);
            var tenant = candidates.FirstOrDefault(r => r.RooftopId is null);
            result[key] = own?.Value ?? tenant?.Value ?? EntitlementCatalog.All[key].Default;
        }
        return result;
    }

    /// <summary>Every entitlement of the context's tenant (past, current and future), by key (ordinal), then start, tenant row first.</summary>
    public async Task<IReadOnlyList<TenantEntitlement>> ListAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Listing entitlements needs a tenant context.");
        var rows = await db.Set<TenantEntitlement>().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
        return rows.OrderBy(e => e.Key, StringComparer.Ordinal).ThenBy(e => e.EffectiveFrom).ThenBy(e => e.RooftopId.HasValue).ThenBy(e => e.RooftopId)
            .ThenBy(e => e.Id).ToList();
    }

    /// <summary>
    /// Grants <paramref name="key"/> = <paramref name="value"/> to the tenant (or one rooftop) over [<paramref name="effectiveFrom"/>,
    /// <paramref name="effectiveTo"/>), audited with tier Operator and <paramref name="reason"/>. See the type remarks.
    /// </summary>
    public async Task<EntitlementWriteResult> GrantAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, string value, DateTime effectiveFrom, DateTime? effectiveTo,
        string contractRef, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId || tenantId == Guid.Empty)
            throw new InvalidOperationException("The context is not bound to the tenant being written.");

        if (key is null || !EntitlementCatalog.All.TryGetValue(key, out var definition))
            return new EntitlementWriteResult.UnknownKey();
        if (definition.TenantLevelOnly && rooftopId is not null)
            return new EntitlementWriteResult.Invalid("rooftopId", "This entitlement is granted to the whole tenant only; leave rooftopId out.");
        if (EntitlementCatalog.Normalize(definition, value, out var normalized) is { } typeError)
            return new EntitlementWriteResult.Invalid("value", typeError);
        var from = ToUtc(effectiveFrom);
        var to = effectiveTo is { } t ? ToUtc(t) : (DateTime?)null;
        if (to <= from)
            return new EntitlementWriteResult.Invalid("effectiveTo", "Must be after effectiveFrom.");
        contractRef = contractRef?.Trim() ?? "";
        if (contractRef.Length == 0)
            return new EntitlementWriteResult.Invalid("contractRef", "Required.");
        if (contractRef.Length > TenantEntitlement.MaxContractRefLength)
            return new EntitlementWriteResult.Invalid("contractRef", $"At most {TenantEntitlement.MaxContractRefLength} characters.");
        if (ReasonError(ref reason) is { } reasonError)
            return reasonError;
        if (rooftopId is { } rooftop && !await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftop, ct))
            return new EntitlementWriteResult.RooftopNotFound();

        var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // Serialises grants of this key for this tenant (every level: cheap, and the overlap read below then sees every commit).
            await LockKeyAsync(db, tenantId, key, ct);

            var periods = await db.Set<TenantEntitlement>().AsNoTracking()
                .Where(e => e.TenantId == tenantId && e.Key == key && e.RooftopId == rooftopId)
                .Select(e => new { e.EffectiveFrom, e.EffectiveTo })
                .ToListAsync(ct);
            if (periods.Any(p => Overlaps(p.EffectiveFrom, p.EffectiveTo, from, to)))
                return new EntitlementWriteResult.Overlap();

            var row = new TenantEntitlement
            {
                Id = Guid.NewGuid(), TenantId = tenantId, RooftopId = rooftopId, Key = key, Value = normalized, EffectiveFrom = from, EffectiveTo = to,
                ContractRef = contractRef, Reason = reason,
            };
            db.Add(row);
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
                await db.SaveChangesAsync(ct);
            if (own is not null)
                await own.CommitAsync(ct);
            return new EntitlementWriteResult.Ok(row.Id, row.RowVersion);
        }
        finally
        {
            if (own is not null)
                await own.DisposeAsync();
        }
    }

    /// <summary>Ends an entitlement at <paramref name="endAt"/> (tier Operator, no row-version check: the Task 8 kill switch). See the type remarks.</summary>
    public Task<EntitlementWriteResult> EndAsync(PlatformDbContext db, Guid entitlementId, DateTime endAt, string reason, CancellationToken ct) =>
        EndAsync(db, entitlementId, endAt, reason, EditableBy.Operator, null, ct);

    /// <summary>
    /// Sets the entitlement's <c>EffectiveTo</c> to <paramref name="endAt"/>, audited with <paramref name="actorTier"/> and
    /// <paramref name="reason"/>. With <paramref name="precondition"/>, a checked write (If-Match): the caller's row version is required
    /// (<see cref="EntitlementWriteResult.PreconditionRequired"/>) and must match (<see cref="EntitlementWriteResult.PreconditionFailed"/>),
    /// checked before the reason and the period rules (a stale caller gets PreconditionFailed, not Invalid).
    /// </summary>
    public async Task<EntitlementWriteResult> EndAsync(
        PlatformDbContext db, Guid entitlementId, DateTime endAt, string reason, EditableBy actorTier, EntitlementPrecondition? precondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Ending an entitlement needs a tenant context.");

        var row = await db.Set<TenantEntitlement>().SingleOrDefaultAsync(e => e.TenantId == tenantId && e.Id == entitlementId, ct);
        if (row is null)
            return new EntitlementWriteResult.NotFound();
        // Plan 4 Task 8 fix round 2 (N1): the version is checked before the period rules, so a caller acting on a stale read learns that
        // (PreconditionFailed: reload) instead of an Invalid computed against a row it never saw.
        if (precondition is not null)
        {
            if (precondition.IfMatch is null)
                return new EntitlementWriteResult.PreconditionRequired();
            if (!row.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
                return new EntitlementWriteResult.PreconditionFailed();
            // The database re-checks the version: a write between our read and this save fails there.
            db.Entry(row).Property(e => e.RowVersion).OriginalValue = precondition.IfMatch;
        }

        if (ReasonError(ref reason) is { } reasonError)
            return reasonError;
        var end = ToUtc(endAt);
        if (end < row.EffectiveFrom)
            return new EntitlementWriteResult.Invalid("endAt", "Must not be before the entitlement's start (effectiveFrom).");
        if (row.EffectiveTo is { } current && end > current)
            return new EntitlementWriteResult.Invalid("endAt", "Must not be after the entitlement's current end: an entitlement is only ever shortened.");

        row.EffectiveTo = end;
        using var actor = db.BeginAuditActor(new AuditActor(actorTier.ToString(), reason));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(row).State = EntityState.Detached;
            return new EntitlementWriteResult.PreconditionFailed();
        }
        return new EntitlementWriteResult.Ok(row.Id, row.RowVersion);
    }

    /// <summary>
    /// Replaces the entitlement <paramref name="entitlementId"/> from <paramref name="effectiveFrom"/> in ONE step (staff console Task 11):
    /// ends it at <paramref name="effectiveFrom"/> (<see cref="EndAsync(PlatformDbContext, Guid, DateTime, string, EditableBy, EntitlementPrecondition?, CancellationToken)"/>,
    /// checked against <paramref name="precondition"/>) and grants <paramref name="value"/> for the same key and level from there to the replaced
    /// period's end (<see cref="GrantAsync"/>). Either both are saved or neither: any refusal rolls back to before the end, in the method's own
    /// transaction, or to a savepoint in the caller's.
    /// <para>
    /// Order of checks: unknown entitlement (<see cref="EntitlementWriteResult.NotFound"/>), the row version (428 / 412, before anything else,
    /// as for an end), a period that has already ended (<c>entitlementId</c>), a start not strictly inside the period (<c>effectiveFrom</c>), a
    /// key the platform does not act on yet (<see cref="EntitlementWriteResult.NotSupported"/>), then the grant's own rules (value, contract
    /// reference, reason, overlap). On success the result is the new row's <see cref="EntitlementWriteResult.Ok"/>.
    /// </para>
    /// <para>Precondition: <paramref name="db"/> has no pending changes (otherwise <see cref="InvalidOperationException"/>).</para>
    /// </summary>
    public async Task<EntitlementWriteResult> ReplaceAsync(
        PlatformDbContext db, Guid entitlementId, string value, DateTime effectiveFrom, string contractRef, string reason, EntitlementPrecondition precondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(precondition);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Replacing an entitlement needs a tenant context.");

        await using var step = await AtomicStep.BeginAsync(db, "EntitlementReplace", entitlementId, ct);
        var replaced = await db.Set<TenantEntitlement>().AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.Id == entitlementId)
            .Select(e => new { e.Key, e.RooftopId, e.EffectiveFrom, e.EffectiveTo, e.RowVersion })
            .SingleOrDefaultAsync(ct);
        if (replaced is null)
            return await step.FailAsync(new EntitlementWriteResult.NotFound(), ct);
        if (precondition.IfMatch is null)
            return await step.FailAsync(new EntitlementWriteResult.PreconditionRequired(), ct);
        if (!replaced.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
            return await step.FailAsync(new EntitlementWriteResult.PreconditionFailed(), ct);

        await LockKeyAsync(db, tenantId, replaced.Key, ct);
        var from = ToUtc(effectiveFrom);
        if (replaced.EffectiveTo is { } ended && ended <= UtcNow)
            return await step.FailAsync(new EntitlementWriteResult.Invalid("entitlementId", "This period has already ended; grant a new one instead."), ct);
        if (from <= replaced.EffectiveFrom)
            return await step.FailAsync(new EntitlementWriteResult.Invalid("effectiveFrom", "Must be after the start of the period being replaced."), ct);
        if (replaced.EffectiveTo is { } to && from >= to)
            return await step.FailAsync(new EntitlementWriteResult.Invalid("effectiveFrom", "Must be before the end of the period being replaced."), ct);
        if (EntitlementCatalog.All.TryGetValue(replaced.Key, out var definition) && !definition.Supported
            && !string.Equals(value?.Trim(), definition.Default, StringComparison.OrdinalIgnoreCase))
            return await step.FailAsync(new EntitlementWriteResult.NotSupported(replaced.Key), ct);

        var end = await EndAsync(db, entitlementId, from, reason, EditableBy.Operator, precondition, ct);
        if (end is not EntitlementWriteResult.Ok)
            return await step.FailAsync(end, ct);
        var grant = await GrantAsync(db, tenantId, replaced.RooftopId, replaced.Key, value ?? "", from, replaced.EffectiveTo, contractRef, reason, ct);
        if (grant is not EntitlementWriteResult.Ok granted)
            return await step.FailAsync(grant, ct);
        step.Touched(granted.EntitlementId);
        await step.CommitAsync(ct);
        return grant;
    }

    /// <summary>
    /// Cancels the scheduled (not yet started) entitlement <paramref name="entitlementId"/> in ONE step, undoing a replace (staff console Task 11
    /// fix round 1): ends it at its own start (an empty period, which applies to no instant) and, when a period of the same key and level ends
    /// exactly where it starts, extends that earlier period to the cancelled one's end (open-ended if it was), so the value in effect before
    /// carries on and the dealer is never left on the default. The earlier period is read under the (tenant, key) lock and written with the
    /// version read, so a concurrent change to it is a <see cref="EntitlementWriteResult.PreconditionFailed"/> and nothing is saved. Either both
    /// halves are saved or neither (own transaction, or a savepoint in the caller's).
    /// <para>
    /// Refusals: unknown (<see cref="EntitlementWriteResult.NotFound"/>), the row version (428 / 412, first), a period that has started by the app
    /// clock or was already cancelled (<see cref="EntitlementWriteResult.Invalid"/> on <c>entitlementId</c>), no reason (<c>reason</c>). Success:
    /// <see cref="EntitlementWriteResult.Cancelled"/> with the extended period's id, if any.
    /// </para>
    /// <para>Precondition: <paramref name="db"/> has no pending changes (otherwise <see cref="InvalidOperationException"/>).</para>
    /// </summary>
    public async Task<EntitlementWriteResult> CancelScheduledAsync(
        PlatformDbContext db, Guid entitlementId, string reason, EntitlementPrecondition precondition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(precondition);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Cancelling an entitlement needs a tenant context.");

        await using var step = await AtomicStep.BeginAsync(db, "EntitlementCancel", entitlementId, ct);
        var scheduled = await db.Set<TenantEntitlement>().AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.Id == entitlementId)
            .Select(e => new { e.Key, e.RooftopId, e.EffectiveFrom, e.EffectiveTo, e.RowVersion })
            .SingleOrDefaultAsync(ct);
        if (scheduled is null)
            return await step.FailAsync(new EntitlementWriteResult.NotFound(), ct);
        if (precondition.IfMatch is null)
            return await step.FailAsync(new EntitlementWriteResult.PreconditionRequired(), ct);
        if (!scheduled.RowVersion.AsSpan().SequenceEqual(precondition.IfMatch))
            return await step.FailAsync(new EntitlementWriteResult.PreconditionFailed(), ct);

        await LockKeyAsync(db, tenantId, scheduled.Key, ct);
        if (scheduled.EffectiveFrom <= UtcNow)
            return await step.FailAsync(new EntitlementWriteResult.Invalid("entitlementId", "This change has already started, so it cannot be cancelled; change the limit instead."), ct);
        if (scheduled.EffectiveTo is { } to && to <= scheduled.EffectiveFrom)
            return await step.FailAsync(new EntitlementWriteResult.Invalid("entitlementId", "This change was already cancelled."), ct);

        var end = await EndAsync(db, entitlementId, scheduled.EffectiveFrom, reason, EditableBy.Operator, precondition, ct);
        if (end is not EntitlementWriteResult.Ok)
            return await step.FailAsync(end, ct);

        // The period that ends exactly where the cancelled one starts (same key and level; not an empty period), read under the lock.
        var start = scheduled.EffectiveFrom;
        var earlier = await db.Set<TenantEntitlement>()
            .Where(e => e.TenantId == tenantId && e.Key == scheduled.Key && e.RooftopId == scheduled.RooftopId && e.Id != entitlementId
                        && e.EffectiveTo == start && e.EffectiveFrom < start)
            .SingleOrDefaultAsync(ct);
        if (earlier is null)
        {
            await step.CommitAsync(ct);
            return new EntitlementWriteResult.Cancelled(entitlementId, null);
        }

        step.Touched(earlier.Id);
        earlier.EffectiveTo = scheduled.EffectiveTo;
        using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason.Trim())))
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return await step.FailAsync(new EntitlementWriteResult.PreconditionFailed(), ct);
            }
        }
        await step.CommitAsync(ct);
        return new EntitlementWriteResult.Cancelled(entitlementId, earlier.Id);
    }

    /// <summary>
    /// One all-or-nothing step of several writes: its own transaction when the context has none, else a savepoint in the caller's. A failure
    /// (a refusal through <see cref="FailAsync"/>, or an exception: the step is disposed without <see cref="CommitAsync"/>) rolls back to the
    /// start of the step and detaches the entitlement rows the step read or wrote, so the context does not keep values that were never saved. Locks
    /// taken inside the step are kept until the transaction ends.
    /// <para>
    /// Precondition: the context has no pending changes. The step's own saves would flush them, and a rollback would then lose them silently,
    /// so <see cref="BeginAsync"/> refuses (throws) instead.
    /// </para>
    /// </summary>
    private sealed class AtomicStep : IAsyncDisposable
    {
        private readonly PlatformDbContext _db;
        private readonly Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? _own;
        private readonly string? _savepoint;
        private readonly HashSet<Guid> _touched = [];
        private readonly HashSet<Guid> _trackedBefore;
        private bool _completed;

        private AtomicStep(PlatformDbContext db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? own, string? savepoint)
        {
            _db = db;
            _own = own;
            _savepoint = savepoint;
            _trackedBefore = db.ChangeTracker.Entries<TenantEntitlement>().Select(e => e.Entity.Id).ToHashSet();
        }

        public static async Task<AtomicStep> BeginAsync(PlatformDbContext db, string name, Guid entitlementId, CancellationToken ct)
        {
            if (db.ChangeTracker.HasChanges())
                throw new InvalidOperationException(
                    "An entitlement replace or cancel needs a context with no pending changes: save or discard them first (a rollback of the step would lose them).");
            AtomicStep step;
            if (db.Database.CurrentTransaction is { } caller)
            {
                await caller.CreateSavepointAsync(name, ct);
                step = new AtomicStep(db, null, name);
            }
            else
            {
                step = new AtomicStep(db, await db.Database.BeginTransactionAsync(ct), null);
            }
            step.Touched(entitlementId);
            return step;
        }

        public void Touched(Guid id) => _touched.Add(id);

        public async Task<EntitlementWriteResult> FailAsync(EntitlementWriteResult result, CancellationToken ct)
        {
            _completed = true;
            await RollBackAsync(ct);
            return result;
        }

        public async Task CommitAsync(CancellationToken ct)
        {
            _completed = true;
            if (_own is not null)
                await _own.CommitAsync(ct);
        }

        private async Task RollBackAsync(CancellationToken ct)
        {
            try
            {
                if (_own is not null)
                    await _own.RollbackAsync(ct);
                else if (_db.Database.CurrentTransaction is { } caller)
                    await caller.RollbackToSavepointAsync(_savepoint!, ct);
            }
            finally
            {
                // Even when the rollback throws: everything the step tracked (read, changed or added) goes; rows the caller tracked
                // before the step and the step never wrote stay.
                foreach (var entry in _db.ChangeTracker.Entries<TenantEntitlement>().ToList())
                    if (entry.State == EntityState.Added || _touched.Contains(entry.Entity.Id) || !_trackedBefore.Contains(entry.Entity.Id))
                        entry.State = EntityState.Detached;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                // Left without commit or refusal: an exception is on its way out. Undo the step; the exception still propagates.
                if (!_completed)
                {
                    try
                    {
                        await RollBackAsync(CancellationToken.None);
                    }
                    catch (Exception e) when (e is DbException or InvalidOperationException)
                    {
                        // The connection or transaction is no longer usable: the caller's transaction cannot commit the step either.
                    }
                }
            }
            finally
            {
                if (_own is not null)
                    await _own.DisposeAsync();
            }
        }
    }

    /// <summary>The exclusive app lock on (tenant, key), held until the transaction ends (re-entrant within it).</summary>
    private static Task LockKeyAsync(PlatformDbContext db, Guid tenantId, string key, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000; "
            + "IF @r < 0 THROW 50090, N'EntitlementService: could not acquire the entitlement lock.', 1;",
            [$"platform.TenantEntitlement:{tenantId:N}:{key}"], ct);

    private static EntitlementWriteResult? ReasonError(ref string reason)
    {
        reason = reason?.Trim() ?? "";
        if (reason.Length == 0)
            return new EntitlementWriteResult.Invalid("reason", "Required.");
        if (reason.Length > TenantEntitlement.MaxReasonLength)
            return new EntitlementWriteResult.Invalid("reason", $"At most {TenantEntitlement.MaxReasonLength} characters.");
        return null;
    }

    /// <summary>Whether two half-open periods intersect (a null end is open-ended; an empty period intersects nothing).</summary>
    internal static bool Overlaps(DateTime aFrom, DateTime? aTo, DateTime bFrom, DateTime? bTo)
    {
        if (aTo <= aFrom || bTo <= bFrom)
            return false;
        return aFrom < (bTo ?? DateTime.MaxValue) && bFrom < (aTo ?? DateTime.MaxValue);
    }

    /// <summary>UTC (unspecified counts as UTC; local is converted), truncated to the millisecond (datetime2(3)).</summary>
    public static DateTime ToUtc(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value,
        };
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }
}

/// <summary>
/// A channel's allowance terms at one rooftop (Plan 4 Task 7, spec 7.6). <see cref="Units"/> is per period, in the channel's units (SMS
/// segments, emails). <see cref="Unlimited"/>: the channel is included with an allowance of 0 (the catalog's documented meaning), or not
/// included at all (the sending gate blocks it first, so no allowance applies).
/// </summary>
public sealed record AllowanceTerms(bool Included, int Units, bool BlockEssential)
{
    public bool Unlimited => !Included || Units == 0;
}
