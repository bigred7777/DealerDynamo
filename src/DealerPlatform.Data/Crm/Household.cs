using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Household : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? PostalCode { get; set; }
    public bool IsDeleted { get; set; }
}

public class HouseholdConfiguration : IEntityTypeConfiguration<Household>
{
    public void Configure(EntityTypeBuilder<Household> b)
    {
        b.ToTable("Household", "crm");
        b.Property(x => x.AddressLine1).HasMaxLength(200);
        b.Property(x => x.Region).HasMaxLength(50);
        b.Property(x => x.PostalCode).HasMaxLength(20);
    }
}
