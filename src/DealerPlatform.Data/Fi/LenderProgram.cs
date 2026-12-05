using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>Rates, terms and advance limits by credit tier; residuals for leases.</summary>
public class LenderProgram : TenantEntity, IAudited
{
    public Guid LenderId { get; set; }
    public string Name { get; set; } = "";
    public string CreditTier { get; set; } = "";
    public bool IsLease { get; set; }
    public int MinTermMonths { get; set; }
    public int MaxTermMonths { get; set; }
    public decimal BaseRate { get; set; }
    public decimal MaxAdvancePercent { get; set; }
    public decimal? ResidualPercent { get; set; }
}

public class LenderProgramConfiguration : IEntityTypeConfiguration<LenderProgram>
{
    public void Configure(EntityTypeBuilder<LenderProgram> b)
    {
        b.ToTable("LenderProgram", "fi");
        b.Property(x => x.CreditTier).HasMaxLength(40);
        b.Property(x => x.BaseRate).HasPrecision(9, 6);
        b.Property(x => x.MaxAdvancePercent).HasPrecision(9, 6);
        b.Property(x => x.ResidualPercent).HasPrecision(9, 6);
        b.HasOne<Lender>().WithMany().HasForeignKey(x => x.LenderId);
        b.HasIndex(x => new { x.TenantId, x.LenderId });
    }
}
