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
        // Lead processing gets or creates a source by name (Plan 3 Task 7): one live source per name, so concurrent first leads of a
        // new source cannot create two.
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("UX_LeadSource_Tenant_Name");
    }
}
