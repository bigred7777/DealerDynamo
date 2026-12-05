using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class RolePermission : TenantEntity, IAudited
{
    public Guid RoleId { get; set; }
    public Guid PermissionId { get; set; }
}

public class RolePermissionConfiguration : IEntityTypeConfiguration<RolePermission>
{
    public void Configure(EntityTypeBuilder<RolePermission> b)
    {
        b.ToTable("RolePermission", "platform");
        b.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId);
        b.HasOne<Permission>().WithMany().HasForeignKey(x => x.PermissionId);
        b.HasIndex(x => new { x.TenantId, x.RoleId, x.PermissionId }).IsUnique();
    }
}
