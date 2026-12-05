using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>Cost and suggested retail for a product by term and mileage.</summary>
public class ProductRate : TenantEntity, IAudited
{
    public Guid ProductId { get; set; }
    public int? TermMonths { get; set; }
    public int? MileageLimit { get; set; }
    public decimal Cost { get; set; }
    public decimal SuggestedRetail { get; set; }
}

public class ProductRateConfiguration : IEntityTypeConfiguration<ProductRate>
{
    public void Configure(EntityTypeBuilder<ProductRate> b)
    {
        b.ToTable("ProductRate", "fi");
        b.HasOne<Product>().WithMany().HasForeignKey(x => x.ProductId);
        b.HasIndex(x => new { x.TenantId, x.ProductId });
    }
}
