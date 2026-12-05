using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>An anonymous visitor, linked to a customer once identified.</summary>
public class ShopperSession : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    /// <summary>Opaque cookie value identifying the visitor.</summary>
    public string VisitorKey { get; set; } = "";
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public Guid? CustomerId { get; set; }
    public bool IsDeleted { get; set; }
}

public class ShopperSessionConfiguration : IEntityTypeConfiguration<ShopperSession>
{
    public void Configure(EntityTypeBuilder<ShopperSession> b)
    {
        b.ToTable("ShopperSession", "web");
        b.Property(x => x.FirstSeenAt).HasColumnType("datetime2(3)");
        b.Property(x => x.LastSeenAt).HasColumnType("datetime2(3)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.VisitorKey }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
