using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class FeatureFlag : TenantEntity, IAudited
{
    public ModuleKey Module { get; set; }
    public bool IsEnabled { get; set; }
}

public class FeatureFlagConfiguration : IEntityTypeConfiguration<FeatureFlag>
{
    public void Configure(EntityTypeBuilder<FeatureFlag> b)
    {
        b.ToTable("FeatureFlag", "platform");
        b.Property(x => x.Module).AsStringEnum();
        b.HasIndex(x => new { x.TenantId, x.Module }).IsUnique();
    }
}
