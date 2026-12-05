using DealerPlatform.Data.Common;
using DealerPlatform.Data.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Reconditioning work on a stock unit, tracked against a service repair order.</summary>
public class ReconOrder : RooftopEntity
{
    public Guid StockUnitId { get; set; }
    /// <summary>The repair order doing the work; same rooftop as this recon order.</summary>
    public Guid? RepairOrderId { get; set; }
    public ReconStatus Status { get; set; }
    public decimal? EstimatedCost { get; set; }
    public DateTime? OpenedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public class ReconOrderConfiguration : IEntityTypeConfiguration<ReconOrder>
{
    public void Configure(EntityTypeBuilder<ReconOrder> b)
    {
        b.ToTable("ReconOrder", "inventory");
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.OpenedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.CompletedAt).HasColumnType("datetime2(3)");
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasOne<RepairOrder>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.RepairOrderId })
            .HasPrincipalKey(r => new { r.TenantId, r.RooftopId, r.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId });
    }
}
