using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

public class Lender : TenantEntity, IAudited
{
    public string Name { get; set; } = "";
    public LenderType Type { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public string? FundingAddress { get; set; }
    /// <summary>Maximum dealer reserve as a rate spread.</summary>
    public decimal? ReserveCap { get; set; }
    public bool IsActive { get; set; } = true;
}

public class LenderConfiguration : IEntityTypeConfiguration<Lender>
{
    public void Configure(EntityTypeBuilder<Lender> b)
    {
        b.ToTable("Lender", "fi");
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.ContactName).HasMaxLength(100);
        b.Property(x => x.ContactEmail).HasMaxLength(320);
        b.Property(x => x.ContactPhone).HasMaxLength(32);
        b.Property(x => x.FundingAddress).HasMaxLength(500);
        b.Property(x => x.ReserveCap).HasPrecision(9, 6);
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
    }
}
