using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>A stock unit financed on a floor plan line.</summary>
public class FloorPlanUnit : RooftopEntity
{
    public Guid FloorPlanLineId { get; set; }
    public Guid StockUnitId { get; set; }
    public decimal AmountFinanced { get; set; }
    public DateOnly FinancedOn { get; set; }
    public DateOnly? NextCurtailmentOn { get; set; }
    public decimal? PayoffAmount { get; set; }
    public DateOnly? PaidOffOn { get; set; }
}

public class FloorPlanUnitConfiguration : IEntityTypeConfiguration<FloorPlanUnit>
{
    public void Configure(EntityTypeBuilder<FloorPlanUnit> b)
    {
        b.ToTable("FloorPlanUnit", "inventory");
        b.HasOne<FloorPlanLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.FloorPlanLineId })
            .HasPrincipalKey(l => new { l.TenantId, l.RooftopId, l.Id });
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        // A unit is financed on at most one open line at a time.
        b.HasIndex(x => new { x.TenantId, x.StockUnitId }).IsUnique().HasFilter("[PaidOffOn] IS NULL");
        b.HasIndex(x => new { x.TenantId, x.FloorPlanLineId });
    }
}
