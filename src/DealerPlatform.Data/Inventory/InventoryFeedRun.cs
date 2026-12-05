using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>One execution of a feed; the latest run is the feed's last result.</summary>
public class InventoryFeedRun : RooftopEntity
{
    public Guid InventoryFeedId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public FeedRunStatus Status { get; set; }
    public int UnitCount { get; set; }
    public string? ErrorMessage { get; set; }
}

public class InventoryFeedRunConfiguration : IEntityTypeConfiguration<InventoryFeedRun>
{
    public void Configure(EntityTypeBuilder<InventoryFeedRun> b)
    {
        b.ToTable("InventoryFeedRun", "inventory");
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.StartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.CompletedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ErrorMessage).HasMaxLength(500);
        b.HasOne<InventoryFeed>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.InventoryFeedId })
            .HasPrincipalKey(f => new { f.TenantId, f.RooftopId, f.Id });
        b.HasIndex(x => new { x.TenantId, x.InventoryFeedId, x.StartedAt });
    }
}
