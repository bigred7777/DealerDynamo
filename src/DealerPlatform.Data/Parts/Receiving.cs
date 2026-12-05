using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>A packing-slip receipt, usually against a purchase order.</summary>
public class Receiving : RooftopEntity
{
    public Guid VendorId { get; set; }
    public Guid? PurchaseOrderId { get; set; }
    public string PackingSlipNumber { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public ReceivingStatus Status { get; set; }
}

public class ReceivingConfiguration : IEntityTypeConfiguration<Receiving>
{
    public void Configure(EntityTypeBuilder<Receiving> b)
    {
        b.ToTable("Receiving", "parts");
        b.Property(x => x.PackingSlipNumber).HasMaxLength(40);
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.Status).AsStringEnum();
        b.AllowsRooftopChildren();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Vendor>().WithMany().HasForeignKey(x => x.VendorId);
        b.BelongsTo<Receiving, PurchaseOrder>(nameof(Receiving.PurchaseOrderId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.VendorId, x.PackingSlipNumber }).IsUnique();
    }
}
