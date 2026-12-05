using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Co-buyer, spouse, business contact. Directed: CustomerId has the given relationship to RelatedCustomerId.</summary>
public class CustomerRelationship : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public Guid RelatedCustomerId { get; set; }
    public string Relationship { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class CustomerRelationshipConfiguration : IEntityTypeConfiguration<CustomerRelationship>
{
    public void Configure(EntityTypeBuilder<CustomerRelationship> b)
    {
        b.ToTable("CustomerRelationship", "crm", t =>
            t.HasCheckConstraint("CK_CustomerRelationship_Distinct", "[CustomerId] <> [RelatedCustomerId]"));
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.RelatedCustomerId);
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.RelatedCustomerId, x.Relationship })
            .IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
