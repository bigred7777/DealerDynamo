using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

public class PurchaseOrderLine : RooftopEntity
{
    public Guid PurchaseOrderId { get; set; }
    public int LineNumber { get; set; }
    public Guid PartId { get; set; }
    public decimal QtyOrdered { get; set; }
    public decimal UnitCost { get; set; }
}

public class PurchaseOrderLineConfiguration : IEntityTypeConfiguration<PurchaseOrderLine>
{
    public void Configure(EntityTypeBuilder<PurchaseOrderLine> b)
    {
        b.ToTable("PurchaseOrderLine", "parts", t => t.HasCheckConstraint("CK_PurchaseOrderLine_Qty", "[QtyOrdered] > 0"));
        b.Property(x => x.QtyOrdered).HasPrecision(18, 4);
        b.AllowsRooftopChildren();
        b.BelongsTo<PurchaseOrderLine, PurchaseOrder>(nameof(PurchaseOrderLine.PurchaseOrderId));
        b.BelongsTo<PurchaseOrderLine, Part>(nameof(PurchaseOrderLine.PartId));
        b.HasIndex(x => new { x.TenantId, x.PurchaseOrderId, x.LineNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.PartId });
    }
}
