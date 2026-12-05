using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>Global catalogue of permission codes such as <c>deal.desk</c>.</summary>
public class Permission : Entity
{
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
}

public class PermissionConfiguration : IEntityTypeConfiguration<Permission>
{
    public void Configure(EntityTypeBuilder<Permission> b)
    {
        b.ToTable("Permission", "platform");
        b.Property(x => x.Code).HasMaxLength(100);
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasIndex(x => x.Code).IsUnique();
    }
}
