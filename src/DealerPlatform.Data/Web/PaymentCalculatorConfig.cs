using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>Default rates, terms and disclaimer shown on vehicle detail pages.</summary>
public class PaymentCalculatorConfig : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public decimal DefaultAprPercent { get; set; }
    public int DefaultTermMonths { get; set; }
    public decimal DefaultDownPaymentPercent { get; set; }
    public string? Disclaimer { get; set; }
    public bool IsDeleted { get; set; }
}

public class PaymentCalculatorConfigConfiguration : IEntityTypeConfiguration<PaymentCalculatorConfig>
{
    public void Configure(EntityTypeBuilder<PaymentCalculatorConfig> b)
    {
        b.ToTable("PaymentCalculatorConfig", "web", t => t.HasCheckConstraint("CK_PaymentCalculatorConfig_Term", "[DefaultTermMonths] > 0"));
        b.Property(x => x.DefaultAprPercent).HasPrecision(9, 6);
        b.Property(x => x.DefaultDownPaymentPercent).HasPrecision(9, 6);
        b.Property(x => x.Disclaimer).HasColumnType("nvarchar(max)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasIndex(x => new { x.TenantId, x.SiteId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
