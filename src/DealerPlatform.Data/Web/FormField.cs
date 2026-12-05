using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class FormField : TenantEntity, ISoftDeletable
{
    public Guid FormId { get; set; }
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public FormFieldType FieldType { get; set; }
    public bool IsRequired { get; set; }
    public int SortOrder { get; set; }
    /// <summary>Choices for a Select field.</summary>
    public string? OptionsJson { get; set; }
    public bool IsDeleted { get; set; }
}

public class FormFieldConfiguration : IEntityTypeConfiguration<FormField>
{
    public void Configure(EntityTypeBuilder<FormField> b)
    {
        b.ToTable("FormField", "web", t => t.HasCheckConstraint("CK_FormField_OptionsJson", "ISJSON([OptionsJson]) = 1"));
        b.Property(x => x.FieldType).AsStringEnum();
        b.Property(x => x.OptionsJson).HasColumnType("nvarchar(max)");
        b.HasOne<Form>().WithMany().HasForeignKey(x => x.FormId);
        b.HasIndex(x => new { x.TenantId, x.FormId, x.Name }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
