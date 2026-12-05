using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Append-only cost entries; the sum is the cost basis. Corrections are offsetting entries.</summary>
public class StockUnitCost : RooftopEntity
{
    public Guid StockUnitId { get; set; }
    public CostType CostType { get; set; }
    public decimal Amount { get; set; }
    public string? Description { get; set; }
    /// <summary>GL linkage: the journal entry that booked this cost (composite tenant FK to accounting.JournalEntry).</summary>
    public Guid? JournalEntryId { get; set; }
}

public class StockUnitCostConfiguration : IEntityTypeConfiguration<StockUnitCost>
{
    public void Configure(EntityTypeBuilder<StockUnitCost> b)
    {
        b.ToTable("StockUnitCost", "inventory");
        b.Property(x => x.CostType).AsStringEnum();
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId });
        b.HasOne<JournalEntry>().WithMany().HasForeignKey(x => x.JournalEntryId);
    }
}
