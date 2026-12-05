using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>Platform-provided site template (global, read-only to the app); tenants pick one and brand it.</summary>
public class Theme : Entity
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Layout and component definitions.</summary>
    public string LayoutJson { get; set; } = "{}";
    public bool IsActive { get; set; } = true;
}

public class ThemeConfiguration : IEntityTypeConfiguration<Theme>
{
    public void Configure(EntityTypeBuilder<Theme> b)
    {
        b.ToTable("Theme", "web", t => t.HasCheckConstraint("CK_Theme_LayoutJson", "ISJSON([LayoutJson]) = 1"));
        b.Property(x => x.Code).HasMaxLength(40);
        b.Property(x => x.LayoutJson).HasColumnType("nvarchar(max)");
        b.HasIndex(x => x.Code).IsUnique();
    }
}
