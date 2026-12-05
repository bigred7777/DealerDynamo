using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// One set of books (legal entity). Rooftops point at it through platform.Rooftop.AccountingCompanyId, so several stores can
/// share one general ledger, journal number sequence and set of periods.
/// </summary>
public class AccountingCompany : TenantEntity, IAudited
{
    public string Name { get; set; } = "";
    public string LegalName { get; set; } = "";
    public string? DealerNumber { get; set; }
    /// <summary>Calendar month (1–12) in which the fiscal year starts.</summary>
    public int FiscalYearStartMonth { get; set; } = 1;
    /// <summary>ISO 4217 code, e.g. USD.</summary>
    public string BaseCurrency { get; set; } = "USD";
}

public class AccountingCompanyConfiguration : IEntityTypeConfiguration<AccountingCompany>
{
    public void Configure(EntityTypeBuilder<AccountingCompany> b)
    {
        b.ToTable("AccountingCompany", "accounting", t =>
        {
            t.HasCheckConstraint("CK_AccountingCompany_FiscalYearStartMonth", "[FiscalYearStartMonth] BETWEEN 1 AND 12");
            t.HasCheckConstraint("CK_AccountingCompany_BaseCurrency", "LEN([BaseCurrency]) = 3");
        });
        b.Property(x => x.DealerNumber).HasMaxLength(40);
        b.Property(x => x.BaseCurrency).HasMaxLength(3).IsFixedLength();
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
    }
}
