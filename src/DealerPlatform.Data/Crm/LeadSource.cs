using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class LeadSource : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public LeadSourceCategory Category { get; set; }
    public string? Provider { get; set; }
    public decimal? CostPerLead { get; set; }
    public bool IsDeleted { get; set; }
}

public class LeadSourceConfiguration : IEntityTypeConfiguration<LeadSource>
{
    public void Configure(EntityTypeBuilder<LeadSource> b)
    {
        b.ToTable("LeadSource", "crm");
        b.Property(x => x.Category).AsStringEnum();
    }
}
