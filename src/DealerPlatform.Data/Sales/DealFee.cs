using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Doc fee, title, registration, dealer-installed accessories.</summary>
public class DealFee : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public string FeeType { get; set; } = "";
    public string? Description { get; set; }
    public decimal Amount { get; set; }
    public bool IsTaxable { get; set; }
}

public class DealFeeConfiguration : IEntityTypeConfiguration<DealFee>
{
    public void Configure(EntityTypeBuilder<DealFee> b)
    {
        b.ToTable("DealFee", "sales");
        b.Property(x => x.FeeType).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.BelongsToDeal(x => x.DealId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
