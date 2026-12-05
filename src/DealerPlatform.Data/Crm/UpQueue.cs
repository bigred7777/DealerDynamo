using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Salesperson rotation for walk-ins at one rooftop. Lowest Position is next up.</summary>
public class UpQueue : RooftopEntity, ISoftDeletable
{
    public Guid UserId { get; set; }
    public int Position { get; set; }
    public UpQueueStatus Status { get; set; }
    public bool IsDeleted { get; set; }
}

public class UpQueueConfiguration : IEntityTypeConfiguration<UpQueue>
{
    public void Configure(EntityTypeBuilder<UpQueue> b)
    {
        b.ToTable("UpQueue", "crm");
        b.Property(x => x.Status).AsStringEnum();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.UserId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
