using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// Period totals per account and department, maintained by accounting.usp_PostJournalEntry for fast statements.
/// <see cref="DepartmentId"/> is <see cref="Guid.Empty"/> for "no department" (so the unique key works) and has no FK (ruling R5).
/// </summary>
public class AccountBalance : CompanyEntity, ILedgerRow
{
    public static readonly Guid NoDepartment = Guid.Empty;

    public Guid AccountId { get; set; }
    public Guid PeriodId { get; set; }
    public Guid DepartmentId { get; set; }
    public decimal DebitTotal { get; set; }
    public decimal CreditTotal { get; set; }
}

public class AccountBalanceConfiguration : IEntityTypeConfiguration<AccountBalance>
{
    public void Configure(EntityTypeBuilder<AccountBalance> b)
    {
        b.ToTable("AccountBalance", "accounting", t =>
            t.HasCheckConstraint("CK_AccountBalance_Totals", "[DebitTotal] >= 0 AND [CreditTotal] >= 0"));
        b.Property(x => x.DepartmentId).HasDefaultValueSql("'00000000-0000-0000-0000-000000000000'");
        b.Property(x => x.DebitTotal).HasPrecision(19, 2);
        b.Property(x => x.CreditTotal).HasPrecision(19, 2);
        b.InCompany();
        b.BelongsToCompanyParent<AccountBalance, Account>(nameof(AccountBalance.AccountId));
        b.BelongsToCompanyParent<AccountBalance, FiscalPeriod>(nameof(AccountBalance.PeriodId));
        b.HasIndex(x => new { x.TenantId, x.AccountId, x.PeriodId, x.DepartmentId }).IsUnique();
    }
}
