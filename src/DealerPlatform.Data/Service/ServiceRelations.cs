using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public static class ServiceRelations
{
    /// <summary>
    /// Links a rooftop-scoped row to a rooftop-scoped parent through (TenantId, RooftopId, FkId) → parent's (TenantId, RooftopId, Id),
    /// so the row can never sit at another rooftop than its parent. The parent declares the alternate key. Works for nullable FKs too
    /// (the constraint skips rows where the FK is null).
    /// </summary>
    public static void BelongsTo<TChild, TParent>(this EntityTypeBuilder<TChild> b, string fkProperty)
        where TChild : RooftopEntity where TParent : RooftopEntity
    {
        b.HasOne<TParent>().WithMany().HasForeignKey(nameof(RooftopEntity.TenantId), nameof(RooftopEntity.RooftopId), fkProperty)
            .HasPrincipalKey(nameof(RooftopEntity.TenantId), nameof(RooftopEntity.RooftopId), nameof(RooftopEntity.Id));
    }

    /// <summary>Declares the (TenantId, RooftopId, Id) key that rooftop-scoped children point at.</summary>
    public static void AllowsRooftopChildren<T>(this EntityTypeBuilder<T> b) where T : RooftopEntity
        => b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName($"AK_{typeof(T).Name}_Tenant_Rooftop_Id");
}
