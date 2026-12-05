using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>An F&amp;I menu template used at one rooftop.</summary>
public class Menu : RooftopEntity, IAudited
{
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class MenuConfiguration : IEntityTypeConfiguration<Menu>
{
    public void Configure(EntityTypeBuilder<Menu> b)
    {
        b.ToTable("Menu", "fi");
        b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName("AK_Menu_Tenant_Rooftop_Id");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Name }).IsUnique();
    }
}
