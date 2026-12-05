using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>A saved customer filter; the definition is JSON interpreted by the application.</summary>
public class Segment : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class SegmentConfiguration : IEntityTypeConfiguration<Segment>
{
    public void Configure(EntityTypeBuilder<Segment> b)
    {
        b.ToTable("Segment", "crm", t => t.HasCheckConstraint("CK_Segment_DefinitionJson", "ISJSON([DefinitionJson]) = 1"));
        b.Property(x => x.DefinitionJson).HasColumnType("nvarchar(max)");
    }
}
