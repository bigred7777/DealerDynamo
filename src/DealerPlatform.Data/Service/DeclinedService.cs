using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Recommended but declined work, kept for follow-up marketing.</summary>
public class DeclinedService : RooftopEntity
{
    public Guid RepairOrderId { get; set; }
    public Guid? InspectionItemId { get; set; }
    public string Description { get; set; } = "";
    public decimal? EstimatedAmount { get; set; }
    public DateTime DeclinedAt { get; set; }
}

public class DeclinedServiceConfiguration : IEntityTypeConfiguration<DeclinedService>
{
    public void Configure(EntityTypeBuilder<DeclinedService> b)
    {
        b.ToTable("DeclinedService", "service");
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.DeclinedAt).HasColumnType("datetime2(3)");
        b.BelongsTo<DeclinedService, RepairOrder>(nameof(DeclinedService.RepairOrderId));
        b.BelongsTo<DeclinedService, InspectionItem>(nameof(DeclinedService.InspectionItemId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.RepairOrderId });
    }
}
