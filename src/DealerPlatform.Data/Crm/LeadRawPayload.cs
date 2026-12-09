using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// Where a stored raw lead is in intake (Plan 3 Task 7). <see cref="Held"/> (Plan 5 Task 4): parsed and kept, but not processed, because
/// the dealer is not active (Suspended); released in arrival order (back to <see cref="Received"/>) when the dealer is reactivated.
/// </summary>
public enum LeadRawPayloadStatus { Received, Processed, Rejected, Held }

/// <summary>
/// The lead exactly as received (ADF/XML or JSON), kept for disputes and reprocessing. Written by <c>LeadIntake</c>: one row per
/// <see cref="DedupeKey"/> in a tenant (a resent lead finds the row it already made), <see cref="ProcessingStatus"/> moved to
/// <c>Processed</c> by lead processing, or stored <c>Rejected</c> with a fixed reason code when it could not be parsed.
/// </summary>
public class LeadRawPayload : TenantEntity, ISoftDeletable
{
    public string Format { get; set; } = "";
    /// <summary>The received bytes: UTF-8 text, or "base64:" + base64 when they are not UTF-8 (see <c>LeadIntake.EncodePayload</c>).</summary>
    public string Payload { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    /// <summary>Lower-case hex SHA-256 of the provider's lead id, else of the received bytes. Unique per tenant.</summary>
    public string DedupeKey { get; set; } = "";
    public LeadRawPayloadStatus ProcessingStatus { get; set; }
    /// <summary>A fixed reason code (never input text) when <see cref="ProcessingStatus"/> is <c>Rejected</c>.</summary>
    public string? RejectReason { get; set; }
    /// <summary>The intake channel that received it (for example <c>adf-email</c>, <c>adf-http</c>, <c>website</c>, <c>manual</c>).</summary>
    public string Source { get; set; } = "";
    /// <summary>
    /// The rooftop intake routed the payload to (also stored for a rejected one), so a reprocess uses it and never a caller's choice. Null only for a
    /// row older than this column: such a row cannot be reprocessed.
    /// </summary>
    public Guid? RooftopId { get; set; }
    /// <summary>
    /// The parsed lead (<c>LeadReceived</c> v1, web JSON, <c>RawPayloadId</c> set) as intake enqueued it, so the reconcile job can
    /// enqueue it again without re-parsing; null for a payload rejected at intake (a held row set aside by the release job as
    /// unreadable keeps it). Personal data, like <see cref="Payload"/>.
    /// </summary>
    public string? ParsedJson { get; set; }
    /// <summary>How many times the reconcile job re-enqueued <c>crm.lead.received</c> for this payload (at most 3).</summary>
    public int ReconcileAttempts { get; set; }
    /// <summary>
    /// Final review C2 (ruling R13): when the release job last let this row go from <see cref="LeadRawPayloadStatus.Held"/> (UTC); null for a
    /// payload never held. Lead processing starts the lead's first-response clock here (<c>Lead.ReleasedAt</c>), not at its arrival.
    /// </summary>
    public DateTime? ReleasedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class LeadRawPayloadConfiguration : IEntityTypeConfiguration<LeadRawPayload>
{
    public void Configure(EntityTypeBuilder<LeadRawPayload> b)
    {
        b.ToTable("LeadRawPayload", "crm", t => t.HasCheckConstraint("CK_LeadRawPayload_ParsedJson", "[ParsedJson] IS NULL OR ISJSON([ParsedJson]) = 1"));
        b.Property(x => x.Format).HasMaxLength(32);
        b.Property(x => x.Payload).HasColumnType("nvarchar(max)");
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.DedupeKey).HasMaxLength(64);
        b.Property(x => x.ProcessingStatus).AsStringEnum();
        b.Property(x => x.RejectReason).HasMaxLength(200);
        b.Property(x => x.Source).HasMaxLength(40);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.Property(x => x.ParsedJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.ReleasedAt).HasColumnType("datetime2(3)");
        // Final review C8: the release job's read (a tenant's held rows, oldest first) seeks this small filtered index.
        b.HasIndex(x => new { x.TenantId, x.ReceivedAt, x.Id }).HasFilter("[ProcessingStatus] = N'Held'").HasDatabaseName("IX_LeadRawPayload_Held");
        // Not filtered on IsDeleted: a resent lead must find its row even after a soft delete, never make a second one.
        b.HasIndex(x => new { x.TenantId, x.DedupeKey }).IsUnique().HasDatabaseName("UX_LeadRawPayload_Tenant_DedupeKey");
    }
}
