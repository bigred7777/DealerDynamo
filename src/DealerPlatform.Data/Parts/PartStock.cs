using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>
/// Per-part quantities. <see cref="OnHand"/> is changed only by trigger parts.trg_PartTransaction_Apply (the app login has a
/// column-level DENY UPDATE on it) and may go negative: parts are routinely sold before the receipt is posted.
/// </summary>
public class PartStock : RooftopEntity
{
    public Guid PartId { get; set; }
    public decimal OnHand { get; set; }
    public decimal OnOrder { get; set; }
    public decimal Reserved { get; set; }
    public decimal Min { get; set; }
    public decimal Max { get; set; }
    public DateTime? LastSaleAt { get; set; }
}

public class PartStockConfiguration : IEntityTypeConfiguration<PartStock>
{
    public void Configure(EntityTypeBuilder<PartStock> b)
    {
        b.ToTable("PartStock", "parts", t =>
        {
            t.HasTrigger("trg_PartStock_InsertGuard");
            t.HasCheckConstraint("CK_PartStock_Reserved", "[Reserved] >= 0");
        });
        foreach (var p in new[] { nameof(PartStock.OnHand), nameof(PartStock.OnOrder), nameof(PartStock.Reserved), nameof(PartStock.Min), nameof(PartStock.Max) })
            b.Property(p).HasPrecision(18, 4);
        b.Property(x => x.LastSaleAt).HasColumnType("datetime2(3)");
        b.BelongsTo<PartStock, Part>(nameof(PartStock.PartId));
        b.HasIndex(x => new { x.TenantId, x.PartId }).IsUnique();
    }
}
