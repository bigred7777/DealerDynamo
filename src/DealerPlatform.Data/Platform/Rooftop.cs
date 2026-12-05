using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Rooftop : TenantEntity
{
    public string Name { get; set; } = "";
    public string DealerCode { get; set; } = "";
    /// <summary>The books this store posts to (several rooftops may share one company); null for tenants without the DMS.</summary>
    public Guid? AccountingCompanyId { get; set; }
}

public class RooftopConfiguration : IEntityTypeConfiguration<Rooftop>
{
    public void Configure(EntityTypeBuilder<Rooftop> b)
    {
        b.ToTable("Rooftop", "platform");
        b.Property(x => x.DealerCode).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.DealerCode }).IsUnique();
        b.HasOne<AccountingCompany>().WithMany().HasForeignKey(x => x.AccountingCompanyId);
    }
}
