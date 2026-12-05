using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>The vehicle sold: exactly one per deal, and only from the deal's own rooftop's stock.</summary>
public class DealVehicle : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid StockUnitId { get; set; }
    public decimal SellingPrice { get; set; }
    public decimal Discount { get; set; }
    public decimal RebatesApplied { get; set; }
}

public class DealVehicleConfiguration : IEntityTypeConfiguration<DealVehicle>
{
    public void Configure(EntityTypeBuilder<DealVehicle> b)
    {
        b.ToTable("DealVehicle", "sales");
        b.BelongsToDeal(x => x.DealId);
        // Explicit 3-column FK; a vehicle from another store is transferred first.
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.DealId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId });
    }
}
