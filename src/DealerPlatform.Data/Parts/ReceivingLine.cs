using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

public class ReceivingLine : RooftopEntity
{
    public Guid ReceivingId { get; set; }
    public int LineNumber { get; set; }
    public Guid? PurchaseOrderLineId { get; set; }
    public Guid PartId { get; set; }
    public decimal QtyReceived { get; set; }
    public decimal UnitCost { get; set; }
}

public class ReceivingLineConfiguration : IEntityTypeConfiguration<ReceivingLine>
{
    public void Configure(EntityTypeBuilder<ReceivingLine> b)
    {
        b.ToTable("ReceivingLine", "parts");
        b.Property(x => x.QtyReceived).HasPrecision(18, 4);
        b.AllowsRooftopChildren();
        b.BelongsTo<ReceivingLine, Receiving>(nameof(ReceivingLine.ReceivingId));
        b.BelongsTo<ReceivingLine, PurchaseOrderLine>(nameof(ReceivingLine.PurchaseOrderLineId));
        b.BelongsTo<ReceivingLine, Part>(nameof(ReceivingLine.PartId));
        b.HasIndex(x => new { x.TenantId, x.ReceivingId, x.LineNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.PartId });
    }
}
