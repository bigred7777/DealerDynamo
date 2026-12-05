using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using DealerPlatform.Data.Common;

namespace DealerPlatform.Data.Sales;

public static class DealRelations
{
    /// <summary>
    /// Links a rooftop-scoped row to its deal through (TenantId, RooftopId, DealId) → Deal's (TenantId, RooftopId, Id) key,
    /// so a deal's rows can never sit at another rooftop. Explicit multi-property FK: the tenant-only rewrite leaves it alone.
    /// </summary>
    public static void BelongsToDeal<T>(this EntityTypeBuilder<T> b, System.Linq.Expressions.Expression<Func<T, Guid>> dealId)
        where T : RooftopEntity
    {
        Link(b, ((System.Linq.Expressions.MemberExpression)dealId.Body).Member.Name);
    }

    /// <summary>Same link for a nullable DealId (e.g. a pre-deal credit application); the FK skips rows without a deal.</summary>
    public static void BelongsToDeal<T>(this EntityTypeBuilder<T> b, System.Linq.Expressions.Expression<Func<T, Guid?>> dealId)
        where T : RooftopEntity
        => Link(b, ((System.Linq.Expressions.MemberExpression)dealId.Body).Member.Name);

    private static void Link<T>(EntityTypeBuilder<T> b, string name) where T : RooftopEntity
    {
        b.HasOne<Deal>().WithMany().HasForeignKey(nameof(RooftopEntity.TenantId), nameof(RooftopEntity.RooftopId), name)
            .HasPrincipalKey(nameof(Deal.TenantId), nameof(Deal.RooftopId), nameof(Deal.Id));
    }
}
