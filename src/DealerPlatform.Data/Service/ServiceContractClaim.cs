using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Claim against a third-party vehicle service contract.</summary>
public class ServiceContractClaim : RooftopEntity
{
    public Guid ROLineId { get; set; }
    public string? ContractNumber { get; set; }
    public string? Provider { get; set; }
    public ClaimStatus Status { get; set; }
    public decimal ClaimedAmount { get; set; }
    public decimal PaidAmount { get; set; }
}

public class ServiceContractClaimConfiguration : IEntityTypeConfiguration<ServiceContractClaim>
{
    public void Configure(EntityTypeBuilder<ServiceContractClaim> b)
    {
        b.ToTable("ServiceContractClaim", "service");
        b.Property(x => x.ContractNumber).HasMaxLength(40);
        b.Property(x => x.Status).AsStringEnum();
        b.BelongsTo<ServiceContractClaim, ROLine>(nameof(ServiceContractClaim.ROLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ROLineId });
    }
}
