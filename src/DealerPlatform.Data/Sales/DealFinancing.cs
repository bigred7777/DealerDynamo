using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Fi;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>The financing (or lease) structure of a deal; at most one per deal.</summary>
public class DealFinancing : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid LenderId { get; set; }
    public int TermMonths { get; set; }
    public decimal Apr { get; set; }
    public decimal BuyRate { get; set; }
    /// <summary>Customer rate; SellRate minus BuyRate is the dealer reserve.</summary>
    public decimal SellRate { get; set; }
    public decimal AmountFinanced { get; set; }
    public decimal Payment { get; set; }
    public DateOnly? FirstPaymentDate { get; set; }
    public decimal? LeaseResidual { get; set; }
    public decimal? MoneyFactor { get; set; }
    public int? MilesPerYear { get; set; }
}

public class DealFinancingConfiguration : IEntityTypeConfiguration<DealFinancing>
{
    public void Configure(EntityTypeBuilder<DealFinancing> b)
    {
        b.ToTable("DealFinancing", "sales");
        b.Property(x => x.Apr).HasPrecision(9, 6);
        b.Property(x => x.BuyRate).HasPrecision(9, 6);
        b.Property(x => x.SellRate).HasPrecision(9, 6);
        b.Property(x => x.MoneyFactor).HasPrecision(9, 6);
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Lender>().WithMany().HasForeignKey(x => x.LenderId);
        b.HasIndex(x => new { x.TenantId, x.DealId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.LenderId });
    }
}
