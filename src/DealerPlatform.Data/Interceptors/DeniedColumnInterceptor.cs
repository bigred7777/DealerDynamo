using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Data.Interceptors;

/// <summary>
/// Mirrors security.ColumnDeny (UPDATE). A detached <c>Update(entity)</c> marks every column modified, which SQL Server rejects with
/// error 230 for a denied column even when the value is unchanged. For Modified entries this clears IsModified on denied columns whose
/// value equals the original, and throws <see cref="DeniedColumnWriteException"/> when the value really changed.
/// A test compares <see cref="DeniedColumns"/> to the table so the two cannot drift.
/// </summary>
public sealed class DeniedColumnInterceptor : SaveChangesInterceptor
{
    /// <summary>Schema-qualified table to the columns dp_app may not update.</summary>
    public static IReadOnlyDictionary<string, string[]> DeniedColumns { get; } = new Dictionary<string, string[]>
    {
        ["web.SiteDomain"] = ["VerifiedAt", "Hostname"],
        ["platform.User"] = ["IdentityProviderSubject"],
        ["parts.PartStock"] = ["OnHand", "PartId", "LastSaleAt"],
    };

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Check(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Check(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Check(DbContext? context)
    {
        if (context is null)
            return;
        context.ChangeTracker.DetectChanges();
        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State == EntityState.Modified))
        {
            var table = $"{entry.Metadata.GetSchema()}.{entry.Metadata.GetTableName()}";
            if (!DeniedColumns.TryGetValue(table, out var columns))
                continue;

            foreach (var property in entry.Properties.Where(p => p.IsModified))
            {
                var column = property.Metadata.GetColumnName();
                if (!columns.Contains(column))
                    continue;
                if (Equals(property.CurrentValue, property.OriginalValue))
                    property.IsModified = false;
                else
                    throw new DeniedColumnWriteException(table, column);
            }
        }
    }
}
