using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class Department : RooftopEntity
{
    public DepartmentType Type { get; set; }
    public string Name { get; set; } = "";
}

public class DepartmentConfiguration : IEntityTypeConfiguration<Department>
{
    public void Configure(EntityTypeBuilder<Department> b)
    {
        b.ToTable("Department", "platform");
        b.Property(x => x.Type).AsStringEnum();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
