using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Append-only price history; the current price is the latest EffectiveFrom per type.</summary>
public class StockUnitPrice : RooftopEntity
{
    public Guid StockUnitId { get; set; }
    public PriceType PriceType { get; set; }
    public decimal Amount { get; set; }
    public DateTime EffectiveFrom { get; set; }
}

public class StockUnitPriceConfiguration : IEntityTypeConfiguration<StockUnitPrice>
{
    public void Configure(EntityTypeBuilder<StockUnitPrice> b)
    {
        b.ToTable("StockUnitPrice", "inventory");
        b.Property(x => x.PriceType).AsStringEnum();
        b.Property(x => x.EffectiveFrom).HasColumnType("datetime2(3)");
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId, x.PriceType, x.EffectiveFrom }).IsUnique();
    }
}
