using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>F&amp;I product catalog entry.</summary>
public class Product : TenantEntity, IAudited
{
    public string Name { get; set; } = "";
    public ProductType Type { get; set; }
    public string? ProviderName { get; set; }
    public bool IsActive { get; set; } = true;
}

public class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> b)
    {
        b.ToTable("Product", "fi");
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.ProviderName).HasMaxLength(100);
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
    }
}
