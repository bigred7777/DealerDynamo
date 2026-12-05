using DealerPlatform.Data.Common;
using DealerPlatform.Data.Parts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class ROPart : RooftopEntity
{
    public Guid ROLineId { get; set; }
    public Guid PartId { get; set; }
    public decimal Qty { get; set; }
    public decimal Cost { get; set; }
    public decimal Sale { get; set; }
}

public class ROPartConfiguration : IEntityTypeConfiguration<ROPart>
{
    public void Configure(EntityTypeBuilder<ROPart> b)
    {
        b.ToTable("ROPart", "service");
        b.Property(x => x.Qty).HasPrecision(18, 4);
        b.AllowsRooftopChildren();
        b.BelongsTo<ROPart, Part>(nameof(ROPart.PartId));
        b.BelongsTo<ROPart, ROLine>(nameof(ROPart.ROLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ROLineId });
        b.HasIndex(x => new { x.TenantId, x.PartId });
    }
}
