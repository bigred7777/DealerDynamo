using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Tenant-customizable pay type (customer pay, warranty, internal, service contract).</summary>
public class PayType : RooftopEntity
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public PayTypeCategory Category { get; set; }
}

public class PayTypeConfiguration : IEntityTypeConfiguration<PayType>
{
    public void Configure(EntityTypeBuilder<PayType> b)
    {
        b.ToTable("PayType", "service");
        b.Property(x => x.Code).HasMaxLength(10);
        b.Property(x => x.Category).AsStringEnum();
        b.AllowsRooftopChildren();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Code }).IsUnique();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
