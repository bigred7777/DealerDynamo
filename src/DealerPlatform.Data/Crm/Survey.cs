using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Survey : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public SurveyKind Kind { get; set; }
    public string? QuestionsJson { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; }
}

public class SurveyConfiguration : IEntityTypeConfiguration<Survey>
{
    public void Configure(EntityTypeBuilder<Survey> b)
    {
        b.ToTable("Survey", "crm", t => t.HasCheckConstraint("CK_Survey_QuestionsJson", "ISJSON([QuestionsJson]) = 1"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.QuestionsJson).HasColumnType("nvarchar(max)");
    }
}
