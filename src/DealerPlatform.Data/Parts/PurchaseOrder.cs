using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using DealerPlatform.Data.Platform;

namespace DealerPlatform.Data.Parts;

public class PurchaseOrder : RooftopEntity
{
    public string PoNumber { get; set; } = "";
    public Guid VendorId { get; set; }
    public PurchaseOrderKind Kind { get; set; }
    public PurchaseOrderStatus Status { get; set; }
    public DateTime? OrderedAt { get; set; }
    public DateTime? ExpectedAt { get; set; }
    public string? Memo { get; set; }
}

public class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrder>
{
    public void Configure(EntityTypeBuilder<PurchaseOrder> b)
    {
        b.ToTable("PurchaseOrder", "parts");
        b.Property(x => x.PoNumber).HasMaxLength(40);
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.OrderedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ExpectedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.Memo).HasMaxLength(500);
        b.AllowsRooftopChildren();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Vendor>().WithMany().HasForeignKey(x => x.VendorId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.PoNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
    }
}
