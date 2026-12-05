using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>A referring customer and the lead they produced.</summary>
public class Referral : TenantEntity, ISoftDeletable
{
    public Guid ReferrerCustomerId { get; set; }
    public Guid LeadId { get; set; }
    public DateTime ReferredAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class ReferralConfiguration : IEntityTypeConfiguration<Referral>
{
    public void Configure(EntityTypeBuilder<Referral> b)
    {
        b.ToTable("Referral", "crm");
        b.Property(x => x.ReferredAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.ReferrerCustomerId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
    }
}
