using System.Text.Json;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Data.Interceptors;

/// <summary>
/// Writes one platform.AuditLog row per added, modified or deleted <see cref="IAudited"/> entry, in the same SaveChanges (same
/// transaction), so a failed save leaves no audit row and a successful one never lacks it. Must be registered after
/// <see cref="SoftDeleteInterceptor"/>: a soft delete then arrives as a Modified entry whose IsDeleted went false to true.
/// </summary>
public sealed class AuditInterceptor : SaveChangesInterceptor
{
    // Per instance (the context creates one interceptor per context): the audit entries added for the save in flight.
    private readonly List<AuditLog> _pending = [];

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        Discard(eventData.Context);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    // A cancelled save (OperationCanceledException) raises SaveChangesCanceled, not SaveChangesFailed: discard the same way.
    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        Discard(eventData.Context);
    }

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        _pending.Clear();
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        _pending.Clear();
        return ValueTask.FromResult(result);
    }

    /// <summary>A failed or cancelled save must not leave its audit rows tracked: a retry would capture the same changes again and duplicate them.</summary>
    private void Discard(DbContext? context)
    {
        if (context is not null)
            foreach (var row in _pending)
            {
                var entry = context.ChangeTracker.Entries<AuditLog>().FirstOrDefault(e => ReferenceEquals(e.Entity, row));
                if (entry is not null)
                    entry.State = EntityState.Detached;
            }

        _pending.Clear();
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Capture(DbContext? context)
    {
        if (context is not PlatformDbContext db)
            return;
        db.ChangeTracker.DetectChanges();

        var rows = new List<AuditLog>();
        foreach (var entry in db.ChangeTracker.Entries()
                     .Where(e => e.Entity is IAudited && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                     .ToList())
        {
            var row = Build(db, entry);
            if (row is not null)
                rows.Add(row);
        }

        if (rows.Count > 0)
        {
            db.AddRange(rows);
            _pending.AddRange(rows);
        }
    }

    private static AuditLog? Build(PlatformDbContext db, EntityEntry entry)
    {
        var tenantId = (entry.Entity as TenantEntity)?.TenantId ?? db.Tenant.TenantId;
        if (tenantId is null || tenantId == Guid.Empty || entry.Entity is not Entity entity)
            return null; // global reference data (no tenant) has no tenant-scoped audit trail

        string action;
        string? before = null, after = null;
        switch (entry.State)
        {
            case EntityState.Added:
                action = AuditSettings.Insert;
                after = Serialize(entry, entry.Properties, p => p.CurrentValue, p => AuditSettings.Marker(null, p.CurrentValue));
                break;
            case EntityState.Deleted:
                action = AuditSettings.Delete;
                before = Serialize(entry, entry.Properties, p => p.OriginalValue, p => AuditSettings.Marker(p.OriginalValue, null) is null ? null : AuditSettings.SetMarker);
                break;
            default:
                var changed = entry.Properties.Where(p => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue)).ToList();
                if (changed.Count == 0)
                    return null;
                var softDeleted = entry.Entity is ISoftDeletable
                                  && changed.Any(p => p.Metadata.Name == nameof(ISoftDeletable.IsDeleted) && p.OriginalValue is false && p.CurrentValue is true);
                action = softDeleted ? AuditSettings.SoftDelete : AuditSettings.Update;
                before = Serialize(entry, changed, p => p.OriginalValue, p => AuditSettings.Marker(p.OriginalValue, p.CurrentValue));
                after = Serialize(entry, changed, p => p.CurrentValue, p => AuditSettings.Marker(p.OriginalValue, p.CurrentValue));
                break;
        }

        var now = DateTime.UtcNow;
        var user = db.Tenant.UserId;
        var by = AuditExtensions.Attribution(db);
        return new AuditLog
        {
            TenantId = tenantId.Value,
            EntityType = entry.Entity.GetType().Name,
            EntityId = entity.Id,
            Action = action,
            BeforeJson = before,
            AfterJson = after,
            UserId = user,
            IpAddress = db.RequestInfo?.IpAddress,
            At = now,
            ActorTier = by.Tier,
            Reason = by.Reason,
            OperatorSubject = by.OperatorSubject,
            ImpersonationSessionId = by.SessionId,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = user,
            UpdatedBy = user,
        };
    }

    private static string Serialize(EntityEntry entry, IEnumerable<PropertyEntry> properties, Func<PropertyEntry, object?> value, Func<PropertyEntry, object?> redacted)
    {
        var entityType = entry.Metadata.ClrType;
        var map = new Dictionary<string, object?>();
        foreach (var p in properties)
        {
            // A property audited under another name (a person's address fingerprint and encrypted name) is a marker under that name, even
            // though its own type would exclude it (people data encryption Task 7, spec E7).
            var name = AuditSettings.AuditName(entityType, p.Metadata.Name);
            if (name == p.Metadata.Name && AuditSettings.IsExcluded(p.Metadata.Name, p.Metadata.ClrType))
                continue;
            map[name] = AuditSettings.IsRedacted(entityType, name) ? redacted(p) : value(p);
        }

        return JsonSerializer.Serialize(map, AuditSettings.Json);
    }
}

public static class AuditExtensions
{
    /// <summary>Records that a sensitive field was read (Action = "Read:{field}"). Inserts the row directly (not via the change tracker), so pending changes are untouched and the row joins the current transaction.</summary>
    public static Task AuditReadAsync(this PlatformDbContext db, string entityType, Guid entityId, string field, CancellationToken ct)
    {
        var action = AuditSettings.ReadPrefix + field;
        if (action.Length > AuditSettings.MaxActionLength)
            throw new ArgumentException($"Audit action '{action}' exceeds {AuditSettings.MaxActionLength} characters.", nameof(field));
        return db.AuditActionAsync(entityType, entityId, action, null, ct);
    }

    /// <summary>
    /// Records an action that is not an entity change (a sensitive read, an impersonated request, an operator action) as one
    /// platform.AuditLog row in the context's tenant, with the context's <see cref="PlatformDbContext.AuditActor"/> (tier and reason) if set. Inserted directly (not via the change tracker): pending changes are untouched,
    /// and the row joins the context's current transaction, if any. <paramref name="afterJson"/> must be JSON or null.
    /// </summary>
    public static async Task AuditActionAsync(this PlatformDbContext db, string entityType, Guid entityId, string action, string? afterJson, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrEmpty(action);
        if (action.Length > AuditSettings.MaxActionLength)
            throw new ArgumentException($"Audit action '{action}' exceeds {AuditSettings.MaxActionLength} characters.", nameof(action));
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Auditing an action needs a tenant context.");

        // Written outside the change tracker so unrelated pending changes are neither saved nor audited here. The statement
        // runs on the context's own connection (session context and RLS apply) and joins its current transaction.
        var now = DateTime.UtcNow;
        var user = db.Tenant.UserId;
        var ip = db.RequestInfo?.IpAddress;
        var (tier, reason, operatorSubject, sessionId) = Attribution(db);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $@"INSERT INTO platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, ActorTier, Reason, OperatorSubject, ImpersonationSessionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
               VALUES ({Guid.NewGuid()}, {tenantId}, {entityType}, {entityId}, {action}, NULL, {afterJson}, {user}, {ip}, {now}, {tier}, {reason}, {operatorSubject}, {sessionId}, {now}, {now}, {user}, {user})", ct);
    }

    /// <summary>
    /// Who an audit row of <paramref name="db"/> is attributed to. Under an impersonation session (Plan 5 Task 6,
    /// <see cref="IRequestInfo.ImpersonationSessionId"/>) always the operator: tier <see cref="AuditSettings.ImpersonationTier"/> and the
    /// session's reason, whatever <see cref="PlatformDbContext.AuditActor"/> the writer set, so no write of the request escapes attribution.
    /// Otherwise the writer's <see cref="PlatformDbContext.AuditActor"/>, if any. The operator's account id whenever the request carries one.
    /// </summary>
    internal static (string? Tier, string? Reason, string? OperatorSubject, Guid? SessionId) Attribution(PlatformDbContext db)
    {
        var request = db.RequestInfo;
        if (request?.ImpersonationSessionId is { } sessionId)
            return (AuditSettings.ImpersonationTier, request.ImpersonationReason, request.OperatorSubject, sessionId);
        return (db.AuditActor?.Tier, db.AuditActor?.Reason, request?.OperatorSubject, null);
    }
}
