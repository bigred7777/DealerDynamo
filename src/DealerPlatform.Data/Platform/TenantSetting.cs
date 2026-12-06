using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A tenant setting, or (with <see cref="RooftopId"/>) a rooftop's override of it (ruling R13; spec 6.1 "per tenant/rooftop"): readers
/// take the rooftop row first, then the tenant row. One row per key at each level (filtered unique indexes).
/// </summary>
public class TenantSetting : TenantEntity, IAudited
{
    /// <summary>Null for the tenant-wide value; set for a rooftop's override. Composite FK (TenantId, RooftopId) → Rooftop.</summary>
    public Guid? RooftopId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class TenantSettingConfiguration : IEntityTypeConfiguration<TenantSetting>
{
    public void Configure(EntityTypeBuilder<TenantSetting> b)
    {
        b.ToTable("TenantSetting", "platform");
        b.Property(x => x.Value).HasColumnType("nvarchar(max)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.Key }, "UX_TenantSetting_Tenant_Key").IsUnique().HasFilter("[RooftopId] IS NULL");
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Key }, "UX_TenantSetting_Tenant_Rooftop_Key").IsUnique()
            .HasFilter("[RooftopId] IS NOT NULL");
    }
}
