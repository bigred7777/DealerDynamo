using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Franchise : RooftopEntity
{
    public string Name { get; set; } = "";
    public string Make { get; set; } = "";
}

public class FranchiseConfiguration : IEntityTypeConfiguration<Franchise>
{
    public void Configure(EntityTypeBuilder<Franchise> b)
    {
        b.ToTable("Franchise", "platform");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
