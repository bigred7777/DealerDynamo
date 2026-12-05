using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class MessageTemplate : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public ContactChannel Channel { get; set; }
    public string? Subject { get; set; }
    /// <summary>May contain merge fields such as {{Customer.FirstName}}.</summary>
    public string Body { get; set; } = "";
    /// <summary>Null for a tenant-wide template.</summary>
    public Guid? RooftopId { get; set; }
    public bool IsDeleted { get; set; }
}

public class MessageTemplateConfiguration : IEntityTypeConfiguration<MessageTemplate>
{
    public void Configure(EntityTypeBuilder<MessageTemplate> b)
    {
        b.ToTable("MessageTemplate", "crm");
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Subject).HasMaxLength(200);
        b.Property(x => x.Body).HasColumnType("nvarchar(max)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
