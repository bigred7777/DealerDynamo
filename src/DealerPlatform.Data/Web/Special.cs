using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class Special : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public SpecialKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Disclaimer { get; set; }
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class SpecialConfiguration : IEntityTypeConfiguration<Special>
{
    public void Configure(EntityTypeBuilder<Special> b)
    {
        b.ToTable("Special", "web", t => t.HasCheckConstraint("CK_Special_Dates", "[StartsAt] IS NULL OR [EndsAt] IS NULL OR [EndsAt] >= [StartsAt]"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.Disclaimer).HasColumnType("nvarchar(max)");
        b.Property(x => x.StartsAt).HasColumnType("datetime2(3)");
        b.Property(x => x.EndsAt).HasColumnType("datetime2(3)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
    }
}
