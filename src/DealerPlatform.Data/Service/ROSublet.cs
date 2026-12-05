using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Outside work performed by a vendor.</summary>
public class ROSublet : RooftopEntity
{
    public Guid ROLineId { get; set; }
    public string Vendor { get; set; } = "";
    public string? Description { get; set; }
    public decimal Cost { get; set; }
    public decimal Sale { get; set; }
}

public class ROSubletConfiguration : IEntityTypeConfiguration<ROSublet>
{
    public void Configure(EntityTypeBuilder<ROSublet> b)
    {
        b.ToTable("ROSublet", "service");
        b.Property(x => x.Description).HasMaxLength(500);
        b.BelongsTo<ROSublet, ROLine>(nameof(ROSublet.ROLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ROLineId });
    }
}
