using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CustomerEmail : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public ContactLabel Label { get; set; }
    public bool IsPrimary { get; set; }
    public string Address { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class CustomerEmailConfiguration : IEntityTypeConfiguration<CustomerEmail>
{
    public void Configure(EntityTypeBuilder<CustomerEmail> b)
    {
        b.ToTable("CustomerEmail", "crm");
        b.Property(x => x.Label).AsStringEnum();
        b.Property(x => x.Address).HasMaxLength(320);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.TenantId, x.Address });
        // The database enforces what the API promises: a live contact point once per customer, and one live primary.
        // Named indexes: the unnamed (TenantId, CustomerId) one is the FK's index and stays unfiltered.
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.Address }, "UX_CustomerEmail_Customer_Address").IsUnique().HasFilter("[IsDeleted] = 0");
        b.HasIndex(x => new { x.TenantId, x.CustomerId }, "UX_CustomerEmail_Customer_Primary").IsUnique()
            .HasFilter("[IsPrimary] = 1 AND [IsDeleted] = 0");
    }
}
