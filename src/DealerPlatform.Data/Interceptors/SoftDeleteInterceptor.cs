using System.Runtime.CompilerServices;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Data.Interceptors;

/// <summary>
/// Turns every <see cref="EntityState.Deleted"/> entry of an <see cref="ISoftDeletable"/> entity into an update that sets
/// IsDeleted = true (and stamps UpdatedAt/UpdatedBy). Other entities, and entities passed to
/// <see cref="SoftDeleteExtensions.HardDelete{T}"/>, are deleted for real.
/// </summary>
public sealed class SoftDeleteInterceptor : SaveChangesInterceptor
{
    internal static readonly ConditionalWeakTable<object, object> HardDeletes = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Convert(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Convert(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Convert(DbContext? context)
    {
        if (context is null)
            return;
        context.ChangeTracker.DetectChanges();
        var now = DateTime.UtcNow;
        var user = (context as PlatformDbContext)?.Tenant.UserId;

        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State == EntityState.Deleted).ToList())
        {
            if (entry.Entity is not ISoftDeletable)
                continue;
            if (HardDeletes.Remove(entry.Entity))
                continue;

            entry.State = EntityState.Unchanged;
            entry.Property(nameof(ISoftDeletable.IsDeleted)).CurrentValue = true;
            if (entry.Entity is Entity)
            {
                entry.Property(nameof(Entity.UpdatedAt)).CurrentValue = now;
                entry.Property(nameof(Entity.UpdatedBy)).CurrentValue = user;
            }
        }
    }
}

public static class SoftDeleteExtensions
{
    /// <summary>Deletes a soft-deletable entity for real (rare, legitimate purges only). Non-soft-deletable entities are removed as usual.</summary>
    public static void HardDelete<T>(this DbContext context, T entity) where T : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity is ISoftDeletable)
            SoftDeleteInterceptor.HardDeletes.AddOrUpdate(entity, entity);
        context.Remove(entity);
    }
}
