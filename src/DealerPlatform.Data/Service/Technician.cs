using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class Technician : RooftopEntity
{
    public Guid UserId { get; set; }
    public string? SkillLevel { get; set; }
    public PayPlan PayPlan { get; set; }
    public string? Team { get; set; }
}

public class TechnicianConfiguration : IEntityTypeConfiguration<Technician>
{
    public void Configure(EntityTypeBuilder<Technician> b)
    {
        b.ToTable("Technician", "service");
        b.Property(x => x.SkillLevel).HasMaxLength(40);
        b.Property(x => x.PayPlan).AsStringEnum();
        b.Property(x => x.Team).HasMaxLength(100);
        b.AllowsRooftopChildren();
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.UserId }).IsUnique();
    }
}
