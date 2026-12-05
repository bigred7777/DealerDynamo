using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>One OFAC, Red Flags, identity or adverse-action check on a deal. Append-only record.</summary>
public class ComplianceCheck : RooftopEntity, IAudited
{
    public Guid? DealId { get; set; }
    public Guid CustomerId { get; set; }
    public ComplianceCheckType CheckType { get; set; }
    public ComplianceResult Result { get; set; }
    public DateTime CheckedAt { get; set; }
    public string? Details { get; set; }
}

public class ComplianceCheckConfiguration : IEntityTypeConfiguration<ComplianceCheck>
{
    public void Configure(EntityTypeBuilder<ComplianceCheck> b)
    {
        b.ToTable("ComplianceCheck", "fi");
        b.Property(x => x.CheckType).AsStringEnum();
        b.Property(x => x.Result).AsStringEnum();
        b.Property(x => x.CheckedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.Details).HasMaxLength(500);
        b.BelongsToDeal(x => x.DealId);
        // DealId is optional, so the rooftop needs its own composite (TenantId, RooftopId) FK.
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
