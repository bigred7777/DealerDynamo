using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class TenantSetting : TenantEntity, IAudited
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class TenantSettingConfiguration : IEntityTypeConfiguration<TenantSetting>
{
    public void Configure(EntityTypeBuilder<TenantSetting> b)
    {
        b.ToTable("TenantSetting", "platform");
        b.Property(x => x.Value).HasColumnType("nvarchar(max)");
        b.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
    }
}
