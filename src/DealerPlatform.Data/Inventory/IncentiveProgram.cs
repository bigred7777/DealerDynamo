using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Global, OEM-wide rebate or incentive by make/model/region/date. Not tenant-owned; read-only for the app.</summary>
public class IncentiveProgram : Entity
{
    public string Name { get; set; } = "";
    public string Make { get; set; } = "";
    public string? Model { get; set; }
    public string Region { get; set; } = "";
    public DateOnly StartsOn { get; set; }
    public DateOnly EndsOn { get; set; }
    public decimal Amount { get; set; }
}

public class IncentiveProgramConfiguration : IEntityTypeConfiguration<IncentiveProgram>
{
    public void Configure(EntityTypeBuilder<IncentiveProgram> b)
    {
        b.ToTable("IncentiveProgram", "inventory", t => t.HasCheckConstraint("CK_IncentiveProgram_Dates", "[EndsOn] >= [StartsOn]"));
        b.Property(x => x.Name).HasMaxLength(100);
        b.Property(x => x.Make).HasMaxLength(100);
        b.Property(x => x.Model).HasMaxLength(100);
        b.Property(x => x.Region).HasMaxLength(40);
        b.HasIndex(x => new { x.Make, x.Region, x.StartsOn, x.EndsOn });
    }
}
