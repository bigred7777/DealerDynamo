using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>Global role blueprint, copied into each tenant by <c>platform.usp_ProvisionTenantRoles</c>.</summary>
public class RoleTemplate : Entity
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public class RoleTemplateConfiguration : IEntityTypeConfiguration<RoleTemplate>
{
    public void Configure(EntityTypeBuilder<RoleTemplate> b)
    {
        b.ToTable("RoleTemplate", "platform");
        b.Property(x => x.Code).HasMaxLength(40);
        b.HasIndex(x => x.Code).IsUnique();
    }
}
