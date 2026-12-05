using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Fi;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>An F&amp;I product sold on a deal (service contract, GAP, maintenance, tire and wheel).</summary>
public class DealProduct : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid ProductId { get; set; }
    public decimal Price { get; set; }
    public decimal Cost { get; set; }
    public int? TermMonths { get; set; }
    public string? ProviderContractNumber { get; set; }
}

public class DealProductConfiguration : IEntityTypeConfiguration<DealProduct>
{
    public void Configure(EntityTypeBuilder<DealProduct> b)
    {
        b.ToTable("DealProduct", "sales");
        b.Property(x => x.ProviderContractNumber).HasMaxLength(40);
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Product>().WithMany().HasForeignKey(x => x.ProductId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
        b.HasIndex(x => new { x.TenantId, x.ProductId });
    }
}
