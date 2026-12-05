using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class InspectionItem : RooftopEntity
{
    public Guid InspectionId { get; set; }
    public string Category { get; set; } = "";
    public string Name { get; set; } = "";
    public InspectionRating Rating { get; set; }
    public string? RecommendedWork { get; set; }
    public decimal? EstimatedAmount { get; set; }
    /// <summary>JSON array of photo/video references.</summary>
    public string? MediaJson { get; set; }
}

public class InspectionItemConfiguration : IEntityTypeConfiguration<InspectionItem>
{
    public void Configure(EntityTypeBuilder<InspectionItem> b)
    {
        b.ToTable("InspectionItem", "service", t => t.HasCheckConstraint("CK_InspectionItem_MediaJson", "ISJSON([MediaJson]) = 1"));
        b.Property(x => x.Category).HasMaxLength(100);
        b.Property(x => x.Rating).AsStringEnum();
        b.Property(x => x.RecommendedWork).HasMaxLength(500);
        b.AllowsRooftopChildren();
        b.BelongsTo<InspectionItem, MultiPointInspection>(nameof(InspectionItem.InspectionId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.InspectionId });
    }
}
