using DealerPlatform.Data.Common;
using DealerPlatform.Data.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>
/// Perpetual-inventory ledger: append-only (grant ReadInsert plus trg_PartTransaction_NoChange). Quantity is signed
/// (sales and issues negative). trg_PartTransaction_Apply adds it to PartStock.OnHand.
/// </summary>
public class PartTransaction : RooftopEntity
{
    public Guid PartId { get; set; }
    public PartTransactionKind Kind { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitCost { get; set; }
    public DateTime OccurredAt { get; set; }
    public Guid? PartsTicketLineId { get; set; }
    public Guid? RoPartId { get; set; }
    public Guid? ReceivingLineId { get; set; }
    public string? Memo { get; set; }
}

public class PartTransactionConfiguration : IEntityTypeConfiguration<PartTransaction>
{
    public void Configure(EntityTypeBuilder<PartTransaction> b)
    {
        b.ToTable("PartTransaction", "parts", t =>
        {
            t.HasTrigger("trg_PartTransaction_Apply");
            t.HasTrigger("trg_PartTransaction_NoChange");
            t.HasCheckConstraint("CK_PartTransaction_Quantity", "[Quantity] <> 0");
        });
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Quantity).HasPrecision(18, 4);
        b.Property(x => x.OccurredAt).HasColumnType("datetime2(3)");
        b.Property(x => x.Memo).HasMaxLength(500);
        b.BelongsTo<PartTransaction, Part>(nameof(PartTransaction.PartId));
        b.BelongsTo<PartTransaction, PartsTicketLine>(nameof(PartTransaction.PartsTicketLineId));
        b.BelongsTo<PartTransaction, ROPart>(nameof(PartTransaction.RoPartId));
        b.BelongsTo<PartTransaction, ReceivingLine>(nameof(PartTransaction.ReceivingLineId));
        b.HasIndex(x => new { x.TenantId, x.PartId, x.OccurredAt });
    }
}
