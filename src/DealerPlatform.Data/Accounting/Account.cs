using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>Chart of accounts entry. A <see cref="ControlType"/> other than None makes it a control account: every line on it needs a ControlNumber.</summary>
public class Account : CompanyEntity, IAudited
{
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public AccountType Type { get; set; }
    public ControlType ControlType { get; set; } = ControlType.None;
    public Guid? DepartmentId { get; set; }
    /// <summary>Line on the OEM financial statement this account rolls up to.</summary>
    public string? OemStatementLine { get; set; }
    public bool IsActive { get; set; } = true;
}

public class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    public void Configure(EntityTypeBuilder<Account> b)
    {
        b.ToTable("Account", "accounting");
        b.Property(x => x.Number).HasMaxLength(40);
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.ControlType).AsStringEnum();
        b.Property(x => x.OemStatementLine).HasMaxLength(40);
        b.InCompany();
        b.AllowsCompanyChildren();
        b.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentId);
        b.HasIndex(x => new { x.TenantId, x.AccountingCompanyId, x.Number }).IsUnique();
    }
}
