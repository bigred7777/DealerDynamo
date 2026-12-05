using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Rooftop : TenantEntity
{
    public string Name { get; set; } = "";
    public string DealerCode { get; set; } = "";
    /// <summary>FK to accounting.AccountingCompany is added in Task 10.</summary>
    public Guid? AccountingCompanyId { get; set; }
}

public class RooftopConfiguration : IEntityTypeConfiguration<Rooftop>
{
    public void Configure(EntityTypeBuilder<Rooftop> b)
    {
        b.ToTable("Rooftop", "platform");
        b.Property(x => x.DealerCode).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.DealerCode }).IsUnique();
    }
}
