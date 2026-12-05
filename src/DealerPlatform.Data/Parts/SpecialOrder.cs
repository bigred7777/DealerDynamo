using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>A part ordered for a customer (optionally tied to a repair order), with deposit and notification.</summary>
public class SpecialOrder : RooftopEntity
{
    public Guid CustomerId { get; set; }
    public Guid PartId { get; set; }
    public Guid? RepairOrderId { get; set; }
    public Guid? PurchaseOrderLineId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Deposit { get; set; }
    public SpecialOrderStatus Status { get; set; }
    public DateTime? NotifiedAt { get; set; }
}

public class SpecialOrderConfiguration : IEntityTypeConfiguration<SpecialOrder>
{
    public void Configure(EntityTypeBuilder<SpecialOrder> b)
    {
        b.ToTable("SpecialOrder", "parts", t => t.HasCheckConstraint("CK_SpecialOrder_Deposit", "[Deposit] >= 0"));
        b.Property(x => x.Quantity).HasPrecision(18, 4);
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.NotifiedAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.BelongsTo<SpecialOrder, Part>(nameof(SpecialOrder.PartId));
        b.BelongsTo<SpecialOrder, RepairOrder>(nameof(SpecialOrder.RepairOrderId));
        b.BelongsTo<SpecialOrder, PurchaseOrderLine>(nameof(SpecialOrder.PurchaseOrderLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
    }
}
