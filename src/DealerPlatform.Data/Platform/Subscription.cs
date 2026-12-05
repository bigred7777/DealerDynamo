using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Subscription : TenantEntity, IAudited
{
    public Guid PlanId { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
}

public class SubscriptionConfiguration : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> b)
    {
        b.ToTable("Subscription", "platform");
        b.Property(x => x.StartsAt).HasColumnType("datetime2(3)");
        b.Property(x => x.EndsAt).HasColumnType("datetime2(3)");
        b.HasOne<Plan>().WithMany().HasForeignKey(x => x.PlanId);
        b.HasIndex(x => new { x.TenantId, x.PlanId });
    }
}
