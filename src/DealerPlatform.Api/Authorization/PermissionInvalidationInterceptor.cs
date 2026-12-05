using System.Collections.Concurrent;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Api.Authorization;

/// <summary>
/// Evicts cached permissions when a save changes who holds what: it collects the users of every added, modified or deleted
/// <see cref="UserRooftopRole"/> (old and new user) and, for a changed <see cref="RolePermission"/>, every user holding that role at
/// any rooftop, and evicts them only after the save has succeeded. A failed save evicts nothing. Registered on the API's
/// <c>PlatformDbContext</c>; changes made through any other path (raw SQL, another process) must call
/// <see cref="PermissionCache.InvalidateAsync"/> themselves, or wait for the 60 s TTL.
/// If the eviction itself fails (Redis down) the save is already committed, so every post-commit failure (including a cancelled caller token, which is ignored) is logged as an error and never thrown.
/// </summary>
public sealed partial class PermissionInvalidationInterceptor(IServiceProvider services, ILogger<PermissionInvalidationInterceptor> logger) : SaveChangesInterceptor
{
    private sealed class Pending
    {
        public readonly HashSet<(Guid TenantId, Guid UserId)> Users = [];
        public readonly HashSet<(Guid TenantId, Guid RoleId)> Roles = [];
        public bool IsEmpty => Users.Count == 0 && Roles.Count == 0;
    }

    private readonly ConcurrentDictionary<DbContextId, Pending> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (Take(eventData.Context) is { } pending)
            InvalidateAsync(eventData.Context!, pending, async: false).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Take(eventData.Context) is { } pending)
            await InvalidateAsync(eventData.Context!, pending, async: true);
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Take(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Take(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(eventData.Context);
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is null)
            return;
        var pending = new Pending();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;
            switch (entry.Entity)
            {
                case UserRooftopRole assignment:
                    pending.Users.Add((assignment.TenantId, assignment.UserId));
                    if (entry.State == EntityState.Modified)
                        pending.Users.Add((assignment.TenantId, (Guid)entry.Property(nameof(UserRooftopRole.UserId)).OriginalValue!));
                    break;
                case RolePermission grant:
                    pending.Roles.Add((grant.TenantId, grant.RoleId));
                    if (entry.State == EntityState.Modified)
                        pending.Roles.Add((grant.TenantId, (Guid)entry.Property(nameof(RolePermission.RoleId)).OriginalValue!));
                    break;
            }
        }
        if (pending.IsEmpty)
            _pending.TryRemove(context.ContextId, out _);
        else
            _pending[context.ContextId] = pending;
    }

    private Pending? Take(DbContext? context) =>
        context is not null && _pending.TryRemove(context.ContextId, out var pending) ? pending : null;

    private async Task InvalidateAsync(DbContext context, Pending pending, bool async)
    {
        var users = new HashSet<(Guid TenantId, Guid UserId)>(pending.Users);
        try
        {
            // Users holding a changed role: read after the save, so the same context (and tenant) sees the committed state.
            foreach (var group in pending.Roles.GroupBy(r => r.TenantId))
            {
                var roleIds = group.Select(r => r.RoleId).ToList();
                var query = context.Set<UserRooftopRole>().AsNoTracking()
                    .Where(x => roleIds.Contains(x.RoleId)).Select(x => x.UserId).Distinct();
                var holders = async ? await query.ToListAsync(CancellationToken.None) : query.ToList();
                foreach (var userId in holders)
                    users.Add((group.Key, userId));
            }

            var cache = services.GetRequiredService<PermissionCache>();
            foreach (var (tenantId, userId) in users)
                await cache.InvalidateAsync(tenantId, userId);
        }
        catch (Exception e)
        {
            // The save is committed; cached permissions may be stale until their TTL (60 s). The save is committed, so nothing here may throw: this includes cancellation of the caller's token, which is deliberately ignored.
            LogInvalidationFailed(logger, e, users.Count);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Permission cache eviction failed after a role change; {UserCount} user(s) may keep stale permissions for up to 60 seconds")]
    private static partial void LogInvalidationFailed(ILogger logger, Exception exception, int userCount);
}
