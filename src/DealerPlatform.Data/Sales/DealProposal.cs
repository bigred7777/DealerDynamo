using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>One desking pencil. Versions are numbered per deal; several may be shown to the customer.</summary>
public class DealProposal : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public int Version { get; set; }
    public decimal SellingPrice { get; set; }
    public decimal DownPayment { get; set; }
    public int TermMonths { get; set; }
    public decimal? Rate { get; set; }
    public decimal? MoneyFactor { get; set; }
    public decimal? Residual { get; set; }
    public decimal Payment { get; set; }
    public DateTime? PresentedAt { get; set; }
}

public class DealProposalConfiguration : IEntityTypeConfiguration<DealProposal>
{
    public void Configure(EntityTypeBuilder<DealProposal> b)
    {
        b.ToTable("DealProposal", "sales");
        b.Property(x => x.Rate).HasPrecision(9, 6);
        b.Property(x => x.MoneyFactor).HasPrecision(9, 6);
        b.Property(x => x.PresentedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId, x.Version }).IsUnique();
    }
}
