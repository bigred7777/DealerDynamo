using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class FormSubmission : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public Guid FormId { get; set; }
    /// <summary>The raw submission as received.</summary>
    public string PayloadJson { get; set; } = "{}";
    public string? IpAddress { get; set; }
    /// <summary>The exact consent wording the visitor saw (TCPA/CASL evidence); required.</summary>
    public string ConsentTextShown { get; set; } = "";
    public DateTime SubmittedAt { get; set; }
    /// <summary>Set when the submission has been turned into a lead.</summary>
    public Guid? LeadId { get; set; }
    public bool IsDeleted { get; set; }
}

public class FormSubmissionConfiguration : IEntityTypeConfiguration<FormSubmission>
{
    public void Configure(EntityTypeBuilder<FormSubmission> b)
    {
        b.ToTable("FormSubmission", "web", t => t.HasCheckConstraint("CK_FormSubmission_PayloadJson", "ISJSON([PayloadJson]) = 1"));
        b.Property(x => x.PayloadJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.IpAddress).HasMaxLength(45);
        b.Property(x => x.ConsentTextShown).HasColumnType("nvarchar(max)").IsRequired();
        b.Property(x => x.SubmittedAt).HasColumnType("datetime2(3)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasOne<Form>().WithMany().HasForeignKey(x => x.FormId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.SubmittedAt });
    }
}
