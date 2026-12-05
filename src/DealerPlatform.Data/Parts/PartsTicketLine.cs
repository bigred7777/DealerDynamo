using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

public class PartsTicketLine : RooftopEntity
{
    public Guid PartsTicketId { get; set; }
    public int LineNumber { get; set; }
    public Guid PartId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal UnitCost { get; set; }
}

public class PartsTicketLineConfiguration : IEntityTypeConfiguration<PartsTicketLine>
{
    public void Configure(EntityTypeBuilder<PartsTicketLine> b)
    {
        b.ToTable("PartsTicketLine", "parts");
        b.Property(x => x.Quantity).HasPrecision(18, 4);
        b.AllowsRooftopChildren();
        b.BelongsTo<PartsTicketLine, PartsTicket>(nameof(PartsTicketLine.PartsTicketId));
        b.BelongsTo<PartsTicketLine, Part>(nameof(PartsTicketLine.PartId));
        b.HasIndex(x => new { x.TenantId, x.PartsTicketId, x.LineNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.PartId });
    }
}
