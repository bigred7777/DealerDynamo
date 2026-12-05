using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

public class PhysicalCount : RooftopEntity
{
    public Guid PhysicalInventoryId { get; set; }
    public Guid PartId { get; set; }
    /// <summary>On-hand snapshot when the count was taken.</summary>
    public decimal ExpectedQty { get; set; }
    public decimal CountedQty { get; set; }
    /// <summary>Computed by the database: counted minus expected.</summary>
    public decimal Variance { get; private set; }
}

public class PhysicalCountConfiguration : IEntityTypeConfiguration<PhysicalCount>
{
    public void Configure(EntityTypeBuilder<PhysicalCount> b)
    {
        b.ToTable("PhysicalCount", "parts");
        b.Property(x => x.ExpectedQty).HasPrecision(18, 4);
        b.Property(x => x.CountedQty).HasPrecision(18, 4);
        b.Property(x => x.Variance).HasPrecision(18, 4).HasComputedColumnSql("[CountedQty] - [ExpectedQty]", stored: true);
        b.BelongsTo<PhysicalCount, PhysicalInventory>(nameof(PhysicalCount.PhysicalInventoryId));
        b.BelongsTo<PhysicalCount, Part>(nameof(PhysicalCount.PartId));
        b.HasIndex(x => new { x.TenantId, x.PhysicalInventoryId, x.PartId }).IsUnique();
    }
}
