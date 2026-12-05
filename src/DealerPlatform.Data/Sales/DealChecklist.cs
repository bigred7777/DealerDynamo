using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Delivery/funding checklist item (stips received, title, insurance proof).</summary>
public class DealChecklist : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public string Item { get; set; } = "";
    public bool IsComplete { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public class DealChecklistConfiguration : IEntityTypeConfiguration<DealChecklist>
{
    public void Configure(EntityTypeBuilder<DealChecklist> b)
    {
        b.ToTable("DealChecklist", "sales");
        b.Property(x => x.CompletedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
