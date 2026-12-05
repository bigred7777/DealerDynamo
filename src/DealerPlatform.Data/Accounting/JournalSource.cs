using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>Journal source code (vehicle sale, RO, parts, cash receipt, AP, payroll import, adjusting). Tenant-wide, shared by all books.</summary>
public class JournalSource : TenantEntity
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class JournalSourceConfiguration : IEntityTypeConfiguration<JournalSource>
{
    public void Configure(EntityTypeBuilder<JournalSource> b)
    {
        b.ToTable("JournalSource", "accounting");
        b.Property(x => x.Code).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
    }
}
