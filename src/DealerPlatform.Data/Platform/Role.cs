using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>Always tenant-owned. <see cref="TemplateCode"/> records the RoleTemplate it was copied from.</summary>
public class Role : TenantEntity, IAudited
{
    public string Name { get; set; } = "";
    public string? TemplateCode { get; set; }
}

public class RoleConfiguration : IEntityTypeConfiguration<Role>
{
    public void Configure(EntityTypeBuilder<Role> b)
    {
        b.ToTable("Role", "platform");
        b.Property(x => x.TemplateCode).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.TemplateCode }).IsUnique().HasFilter("[TemplateCode] IS NOT NULL");
    }
}
