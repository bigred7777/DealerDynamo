using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>An RO line submitted to the OEM for warranty payment.</summary>
public class WarrantyClaim : RooftopEntity
{
    public Guid ROLineId { get; set; }
    public string? ClaimNumber { get; set; }
    public ClaimStatus Status { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public decimal ClaimedAmount { get; set; }
    public decimal PaidAmount { get; set; }
}

public class WarrantyClaimConfiguration : IEntityTypeConfiguration<WarrantyClaim>
{
    public void Configure(EntityTypeBuilder<WarrantyClaim> b)
    {
        b.ToTable("WarrantyClaim", "service");
        b.Property(x => x.ClaimNumber).HasMaxLength(40);
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SubmittedAt).HasColumnType("datetime2(3)");
        b.BelongsTo<WarrantyClaim, ROLine>(nameof(WarrantyClaim.ROLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ROLineId });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
    }
}
