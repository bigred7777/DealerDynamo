using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

public class DealBuyer : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid CustomerId { get; set; }
    public BuyerRole Role { get; set; }
}

public class DealBuyerConfiguration : IEntityTypeConfiguration<DealBuyer>
{
    public void Configure(EntityTypeBuilder<DealBuyer> b)
    {
        b.ToTable("DealBuyer", "sales");
        b.Property(x => x.Role).AsStringEnum();
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId, x.CustomerId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
    }
}
