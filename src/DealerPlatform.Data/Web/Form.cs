using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>A lead form; each maps to a lead type and lead source.</summary>
public class Form : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Name { get; set; } = "";
    public FormKind Kind { get; set; }
    public LeadType LeadType { get; set; }
    public Guid LeadSourceId { get; set; }
    public bool IsDeleted { get; set; }
}

public class FormConfiguration : IEntityTypeConfiguration<Form>
{
    public void Configure(EntityTypeBuilder<Form> b)
    {
        b.ToTable("Form", "web");
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.LeadType).AsStringEnum();
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasOne<LeadSource>().WithMany().HasForeignKey(x => x.LeadSourceId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.Name }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
