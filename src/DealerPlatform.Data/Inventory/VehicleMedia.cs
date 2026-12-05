using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Ordered photo, video or 360 spin URI for a stock unit.</summary>
public class VehicleMedia : RooftopEntity
{
    public Guid StockUnitId { get; set; }
    public MediaKind Kind { get; set; }
    public string Uri { get; set; } = "";
    public int SortOrder { get; set; }
}

public class VehicleMediaConfiguration : IEntityTypeConfiguration<VehicleMedia>
{
    public void Configure(EntityTypeBuilder<VehicleMedia> b)
    {
        b.ToTable("VehicleMedia", "inventory");
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Uri).HasMaxLength(2000);
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId, x.SortOrder });
    }
}
