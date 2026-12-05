using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Customer : TenantEntity, ISoftDeletable
{
    public CustomerType Type { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? CompanyName { get; set; }
    public ContactChannel? PreferredContactMethod { get; set; }
    /// <summary>BCP 47 tag, e.g. "en", "es".</summary>
    public string? PreferredLanguage { get; set; }
    public Guid? PrimaryRooftopId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public Guid? HouseholdId { get; set; }
    public LifecycleStage LifecycleStage { get; set; }
    public string? Source { get; set; }
    public bool IsDeleted { get; set; }
}

public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
{
    public void Configure(EntityTypeBuilder<Customer> b)
    {
        b.ToTable("Customer", "crm");
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.PreferredContactMethod).AsStringEnum();
        b.Property(x => x.LifecycleStage).AsStringEnum();
        b.Property(x => x.CompanyName).HasMaxLength(200);
        b.Property(x => x.PreferredLanguage).HasMaxLength(16);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.PrimaryRooftopId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId);
        b.HasOne<Household>().WithMany().HasForeignKey(x => x.HouseholdId);
        b.HasIndex(x => new { x.TenantId, x.LastName, x.FirstName });
    }
}
