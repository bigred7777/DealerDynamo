using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// One debit or credit of a posted entry. Written only by accounting.usp_PostJournalEntry, which guarantees the entry balances;
/// immutable for every login (trg_JournalLine_NoChange). <see cref="RooftopId"/> keeps store-level reporting inside shared books.
/// </summary>
public class JournalLine : CompanyEntity, ILedgerRow
{
    public Guid EntryId { get; set; }
    public int LineNo { get; set; }
    public Guid AccountId { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    /// <summary>Stock #, customer #, vendor # or employee # on control accounts; schedules are computed from it.</summary>
    public string? ControlNumber { get; set; }
    public Guid? DepartmentId { get; set; }
    public Guid? RooftopId { get; set; }
    public string? Memo { get; set; }
}

public class JournalLineConfiguration : IEntityTypeConfiguration<JournalLine>
{
    public void Configure(EntityTypeBuilder<JournalLine> b)
    {
        b.ToTable("JournalLine", "accounting", t =>
        {
            t.HasTrigger("trg_JournalLine_NoChange");
            t.HasCheckConstraint("CK_JournalLine_DebitXorCredit", "([Debit] > 0 AND [Credit] = 0) OR ([Credit] > 0 AND [Debit] = 0)");
        });
        b.Property(x => x.Debit).HasPrecision(19, 2);
        b.Property(x => x.Credit).HasPrecision(19, 2);
        b.Property(x => x.ControlNumber).HasMaxLength(40);
        b.Property(x => x.Memo).HasMaxLength(500);
        b.InCompany();
        b.HasOne<JournalEntry>().WithMany(e => e.Lines)
            .HasForeignKey(x => new { x.TenantId, x.AccountingCompanyId, x.EntryId })
            .HasPrincipalKey(e => new { e.TenantId, e.AccountingCompanyId, e.Id });
        b.BelongsToCompanyParent<JournalLine, Account>(nameof(JournalLine.AccountId));
        b.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.EntryId, x.LineNo }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.AccountId, x.ControlNumber });
    }
}
