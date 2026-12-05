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

    private static void Capture(DbContext? context)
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
            db.AddRange(rows);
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
                after = Serialize(entry.Properties, p => p.CurrentValue);
                break;
            case EntityState.Deleted:
                action = AuditSettings.Delete;
                before = Serialize(entry.Properties, p => p.OriginalValue);
                break;
            default:
                var changed = entry.Properties.Where(p => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue)).ToList();
                if (changed.Count == 0)
                    return null;
                var softDeleted = entry.Entity is ISoftDeletable
                                  && changed.Any(p => p.Metadata.Name == nameof(ISoftDeletable.IsDeleted) && p.OriginalValue is false && p.CurrentValue is true);
                action = softDeleted ? AuditSettings.SoftDelete : AuditSettings.Update;
                before = Serialize(changed, p => p.OriginalValue);
                after = Serialize(changed, p => p.CurrentValue);
                break;
        }

        var now = DateTime.UtcNow;
        var user = db.Tenant.UserId;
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
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = user,
            UpdatedBy = user,
        };
    }

    private static string Serialize(IEnumerable<PropertyEntry> properties, Func<PropertyEntry, object?> value)
    {
        var map = new Dictionary<string, object?>();
        foreach (var p in properties)
        {
            if (AuditSettings.IsExcluded(p.Metadata.Name, p.Metadata.ClrType))
                continue;
            map[p.Metadata.Name] = value(p);
        }

        return JsonSerializer.Serialize(map, AuditSettings.Json);
    }
}

public static class AuditExtensions
{
    /// <summary>Records that a sensitive field was read (Action = "Read:{field}"). Saves immediately, which also saves any other pending changes.</summary>
    public static async Task AuditReadAsync(this PlatformDbContext db, string entityType, Guid entityId, string field, CancellationToken ct)
    {
        var action = AuditSettings.ReadPrefix + field;
        if (action.Length > AuditSettings.MaxActionLength)
            throw new ArgumentException($"Audit action '{action}' exceeds {AuditSettings.MaxActionLength} characters.", nameof(field));
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Auditing a read needs a tenant context.");

        var now = DateTime.UtcNow;
        db.Add(new AuditLog
        {
            TenantId = tenantId,
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            UserId = db.Tenant.UserId,
            IpAddress = db.RequestInfo?.IpAddress,
            At = now,
        });
        await db.SaveChangesAsync(ct);
    }
}
