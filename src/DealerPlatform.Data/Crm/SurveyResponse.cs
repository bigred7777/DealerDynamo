using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class SurveyResponse : TenantEntity, ISoftDeletable
{
    public Guid SurveyId { get; set; }
    public Guid CustomerId { get; set; }
    /// <summary>Overall score (CSI), 0-10.</summary>
    public int? Score { get; set; }
    public string? Comment { get; set; }
    public string? AnswersJson { get; set; }
    public DateTime RespondedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class SurveyResponseConfiguration : IEntityTypeConfiguration<SurveyResponse>
{
    public void Configure(EntityTypeBuilder<SurveyResponse> b)
    {
        b.ToTable("SurveyResponse", "crm", t =>
        {
            t.HasCheckConstraint("CK_SurveyResponse_AnswersJson", "ISJSON([AnswersJson]) = 1");
            t.HasCheckConstraint("CK_SurveyResponse_Score", "[Score] BETWEEN 0 AND 10");
        });
        b.Property(x => x.Comment).HasMaxLength(500);
        b.Property(x => x.AnswersJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.RespondedAt).HasColumnType("datetime2(3)");
        b.HasOne<Survey>().WithMany().HasForeignKey(x => x.SurveyId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
    }
}
