using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>Compliance record of what was offered, selected and declined when a menu was shown on a deal.</summary>
public class MenuPresentation : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid MenuId { get; set; }
    public DateTime PresentedAt { get; set; }
    public string OfferedJson { get; set; } = "[]";
    public string SelectedJson { get; set; } = "[]";
    public string DeclinedJson { get; set; } = "[]";
    public DateTime? CustomerAcknowledgedAt { get; set; }
}

public class MenuPresentationConfiguration : IEntityTypeConfiguration<MenuPresentation>
{
    public void Configure(EntityTypeBuilder<MenuPresentation> b)
    {
        b.ToTable("MenuPresentation", "fi", t =>
        {
            t.HasCheckConstraint("CK_MenuPresentation_OfferedJson", "ISJSON([OfferedJson]) = 1");
            t.HasCheckConstraint("CK_MenuPresentation_SelectedJson", "ISJSON([SelectedJson]) = 1");
            t.HasCheckConstraint("CK_MenuPresentation_DeclinedJson", "ISJSON([DeclinedJson]) = 1");
        });
        b.Property(x => x.OfferedJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.SelectedJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.DeclinedJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.PresentedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.CustomerAcknowledgedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Menu>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.MenuId })
            .HasPrincipalKey(m => new { m.TenantId, m.RooftopId, m.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
