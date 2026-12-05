using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CustomerAddress : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public ContactLabel Label { get; set; }
    public bool IsPrimary { get; set; }
    public string Line1 { get; set; } = "";
    public string? Line2 { get; set; }
    public string City { get; set; } = "";
    public string Region { get; set; } = "";
    public string PostalCode { get; set; } = "";
    public string Country { get; set; } = "US";
    public bool IsDeleted { get; set; }
}

public class CustomerAddressConfiguration : IEntityTypeConfiguration<CustomerAddress>
{
    public void Configure(EntityTypeBuilder<CustomerAddress> b)
    {
        b.ToTable("CustomerAddress", "crm");
        b.Property(x => x.Label).AsStringEnum();
        b.Property(x => x.Line1).HasMaxLength(200);
        b.Property(x => x.Line2).HasMaxLength(200);
        b.Property(x => x.Region).HasMaxLength(50);
        b.Property(x => x.PostalCode).HasMaxLength(20);
        b.Property(x => x.Country).HasMaxLength(2);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
    }
}
