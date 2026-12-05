using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// Posted journal entry header. Written only by accounting.usp_PostJournalEntry (dp_app: ReadProcWrite, i.e. SELECT only) and never changed afterwards
/// (trg_JournalEntry_NoChange, for every login); mistakes are corrected by a reversing entry (<see cref="ReversesEntryId"/>).
/// </summary>
public class JournalEntry : CompanyEntity, ILedgerRow
{
    public long Number { get; set; }
    public Guid SourceId { get; set; }
    public string SourceDocumentType { get; set; } = "";
    public Guid? SourceDocumentId { get; set; }
    /// <summary>
    /// 1 for a source document's first posting; n + 1 for the posting that replaces revision n after it was reversed (ruling R15).
    /// A reversal carries the revision it undoes.
    /// </summary>
    public short SourceRevision { get; set; } = 1;
    public DateOnly PostingDate { get; set; }
    public Guid PeriodId { get; set; }
    public string Description { get; set; } = "";
    public Guid? ReversesEntryId { get; set; }
    public List<JournalLine> Lines { get; set; } = [];
}

public class JournalEntryConfiguration : IEntityTypeConfiguration<JournalEntry>
{
    public void Configure(EntityTypeBuilder<JournalEntry> b)
    {
        b.ToTable("JournalEntry", "accounting", t =>
        {
            t.HasTrigger("trg_JournalEntry_NoChange");
            t.HasCheckConstraint("CK_JournalEntry_NotSelfReversing", "[ReversesEntryId] IS NULL OR [ReversesEntryId] <> [Id]");
            t.HasCheckConstraint("CK_JournalEntry_SourceRevision", "[SourceRevision] >= 1");
        });
        b.Property(x => x.SourceDocumentType).HasMaxLength(40);
        b.Property(x => x.SourceRevision).HasDefaultValue((short)1);
        b.Property(x => x.PostingDate).HasColumnType("date");
        b.Property(x => x.Description).HasMaxLength(500);
        b.InCompany();
        b.AllowsCompanyChildren();
        b.HasOne<JournalSource>().WithMany().HasForeignKey(x => x.SourceId);
        b.BelongsToCompanyParent<JournalEntry, FiscalPeriod>(nameof(JournalEntry.PeriodId));
        b.BelongsToCompanyParent<JournalEntry, JournalEntry>(nameof(JournalEntry.ReversesEntryId));
        b.HasIndex(x => new { x.TenantId, x.AccountingCompanyId, x.Number }).IsUnique();
        // Idempotency: one original posting per source document revision (a retry after a timeout hits this index, error 2601) ...
        b.HasIndex(x => new { x.TenantId, x.AccountingCompanyId, x.SourceDocumentType, x.SourceDocumentId, x.SourceRevision })
            .IsUnique()
            .HasFilter("[SourceDocumentId] IS NOT NULL AND [ReversesEntryId] IS NULL")
            .HasDatabaseName(LedgerPosting.SourceDocumentIndex);
        // ... and one reversal per entry.
        b.HasIndex(x => x.ReversesEntryId)
            .IsUnique()
            .HasFilter("[ReversesEntryId] IS NOT NULL")
            .HasDatabaseName(LedgerPosting.ReversalIndex);
    }
}
