using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Team : TenantEntity
{
    public string Name { get; set; } = "";
    /// <summary>Null for a tenant-wide team. The composite FK is only enforced when this is set.</summary>
    public Guid? RooftopId { get; set; }
}

public class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> b)
    {
        b.ToTable("Team", "platform");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
