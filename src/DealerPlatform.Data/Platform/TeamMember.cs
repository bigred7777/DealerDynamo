using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class TeamMember : TenantEntity
{
    public Guid TeamId { get; set; }
    public Guid UserId { get; set; }
}

public class TeamMemberConfiguration : IEntityTypeConfiguration<TeamMember>
{
    public void Configure(EntityTypeBuilder<TeamMember> b)
    {
        b.ToTable("TeamMember", "platform");
        b.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.TeamId, x.UserId }).IsUnique();
    }
}
