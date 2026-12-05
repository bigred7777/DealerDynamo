using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class UserRooftopRole : TenantEntity, IAudited
{
    public Guid UserId { get; set; }
    public Guid RooftopId { get; set; }
    public Guid RoleId { get; set; }
}

public class UserRooftopRoleConfiguration : IEntityTypeConfiguration<UserRooftopRole>
{
    public void Configure(EntityTypeBuilder<UserRooftopRole> b)
    {
        b.ToTable("UserRooftopRole", "platform");
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId);
        b.HasIndex(x => new { x.TenantId, x.UserId, x.RooftopId, x.RoleId }).IsUnique();
    }
}
