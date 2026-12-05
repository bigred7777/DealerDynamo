using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Global reference: an OEM recall campaign, identified by its campaign number.</summary>
public class Recall : Entity
{
    public string CampaignNumber { get; set; } = "";
    public string Make { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public DateOnly? IssuedOn { get; set; }
}

public class RecallConfiguration : IEntityTypeConfiguration<Recall>
{
    public void Configure(EntityTypeBuilder<Recall> b)
    {
        b.ToTable("Recall", "service");
        b.Property(x => x.CampaignNumber).HasMaxLength(40);
        b.Property(x => x.Title).HasMaxLength(500);
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasIndex(x => new { x.Make, x.CampaignNumber }).IsUnique();
    }
}
