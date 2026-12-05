using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// Accounting period. Postings take an update lock on the covering period row, and closing a period updates that row, so a
/// close waits for in-flight postings and a posting after the close sees the new status (accounting.usp_PostJournalEntry).
/// </summary>
public class FiscalPeriod : CompanyEntity, IAudited
{
    public int Year { get; set; }
    public int Period { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public FiscalPeriodStatus Status { get; set; }
}

public class FiscalPeriodConfiguration : IEntityTypeConfiguration<FiscalPeriod>
{
    public void Configure(EntityTypeBuilder<FiscalPeriod> b)
    {
        b.ToTable("FiscalPeriod", "accounting", t =>
        {
            t.HasCheckConstraint("CK_FiscalPeriod_Dates", "[EndDate] >= [StartDate]");
            t.HasCheckConstraint("CK_FiscalPeriod_Period", "[Period] BETWEEN 1 AND 13");
        });
        b.Property(x => x.StartDate).HasColumnType("date");
        b.Property(x => x.EndDate).HasColumnType("date");
        b.Property(x => x.Status).AsStringEnum();
        b.InCompany();
        b.AllowsCompanyChildren();
        b.HasIndex(x => new { x.TenantId, x.AccountingCompanyId, x.Year, x.Period }).IsUnique();
        // The posting procedure finds the period covering a date.
        b.HasIndex(x => new { x.TenantId, x.AccountingCompanyId, x.StartDate, x.EndDate });
    }
}
