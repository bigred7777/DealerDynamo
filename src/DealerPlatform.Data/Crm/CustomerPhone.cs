using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CustomerPhone : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public ContactLabel Label { get; set; }
    public bool IsPrimary { get; set; }
    /// <summary>E.164.</summary>
    public string Number { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class CustomerPhoneConfiguration : IEntityTypeConfiguration<CustomerPhone>
{
    public void Configure(EntityTypeBuilder<CustomerPhone> b)
    {
        b.ToTable("CustomerPhone", "crm");
        b.Property(x => x.Label).AsStringEnum();
        b.Property(x => x.Number).HasMaxLength(32);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.TenantId, x.Number });
        // The database enforces what the API promises: a live contact point once per customer, and one live primary.
        // Named indexes: the unnamed (TenantId, CustomerId) one is the FK's index and stays unfiltered.
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.Number }, "UX_CustomerPhone_Customer_Number").IsUnique().HasFilter("[IsDeleted] = 0");
        b.HasIndex(x => new { x.TenantId, x.CustomerId }, "UX_CustomerPhone_Customer_Primary").IsUnique()
            .HasFilter("[IsPrimary] = 1 AND [IsDeleted] = 0");
    }
}
