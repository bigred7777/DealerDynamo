using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>The tenant itself. Its own <see cref="Entity.Id"/> is the tenant id; there is no TenantId column.</summary>
public class Tenant : Entity
{
    public string Name { get; set; } = "";
    public TenantStatus Status { get; set; }

    /// <summary>
    /// When the trial ends (UTC), set only while <see cref="Status"/> is <see cref="TenantStatus.Trial"/>: written by
    /// <c>platform.usp_SetTenantStatus</c>, which clears it for every other status. Informational; nothing ends a trial automatically.
    /// </summary>
    public DateTime? TrialEndsAt { get; set; }
}

public class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> b)
    {
        b.ToTable("Tenant", "platform");
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.TrialEndsAt).HasColumnType("datetime2(3)");
    }
}
