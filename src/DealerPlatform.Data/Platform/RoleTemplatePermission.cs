using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class RoleTemplatePermission : Entity
{
    public Guid RoleTemplateId { get; set; }
    public Guid PermissionId { get; set; }
}

public class RoleTemplatePermissionConfiguration : IEntityTypeConfiguration<RoleTemplatePermission>
{
    public void Configure(EntityTypeBuilder<RoleTemplatePermission> b)
    {
        b.ToTable("RoleTemplatePermission", "platform");
        b.HasOne<RoleTemplate>().WithMany().HasForeignKey(x => x.RoleTemplateId);
        b.HasOne<Permission>().WithMany().HasForeignKey(x => x.PermissionId);
        b.HasIndex(x => new { x.RoleTemplateId, x.PermissionId }).IsUnique();
    }
}
