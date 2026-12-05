using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>A tenant-configured follow-up cadence, e.g. "Internet lead: call within 5 min, email day 1, text day 2".</summary>
public class SalesProcess : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public LeadSourceCategory? AppliesToSourceCategory { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; }
}

public class SalesProcessConfiguration : IEntityTypeConfiguration<SalesProcess>
{
    public void Configure(EntityTypeBuilder<SalesProcess> b)
    {
        b.ToTable("SalesProcess", "crm");
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.AppliesToSourceCategory).AsStringEnum();
    }
}
