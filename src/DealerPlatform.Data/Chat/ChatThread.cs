using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Chat;

/// <summary>
/// A chat conversation of one dealership (chat plan Task 1). At most one <see cref="ChatThreadKind.Support"/> thread per tenant
/// (<c>UX_Thread_Support</c>) and one <see cref="ChatThreadKind.Direct"/> thread per pair of users (<c>UX_Thread_DirectKey</c>).
/// <see cref="LastSeq"/> is the sequence of the newest message; <see cref="LastDealerSeq"/> and <see cref="LastStaffSeq"/> are the
/// newest sequences sent by each side of a support thread. Manifest ReadWrite (no delete). Not audited: it holds counters only.
/// </summary>
public class ChatThread : TenantEntity
{
    /// <summary>Length of <see cref="DirectKey"/>: two "D" format ids and a colon.</summary>
    public const int DirectKeyLength = 73;

    public ChatThreadKind Kind { get; set; }

    /// <summary>For a direct thread, <see cref="DirectKeyFor"/> of its two users; null for the support thread.</summary>
    public string? DirectKey { get; set; }

    public long LastSeq { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public long LastDealerSeq { get; set; }
    public long LastStaffSeq { get; set; }

    /// <summary>
    /// The key of the direct thread between two users, whichever order they are given in: both ids in lowercase "D" format, the
    /// ordinally lower string first, joined by a colon. Ordinal string order on purpose: <see cref="Guid.CompareTo(Guid)"/> and SQL
    /// Server's uniqueidentifier order both differ from it, and every caller must build the same key.
    /// </summary>
    public static string DirectKeyFor(Guid a, Guid b)
    {
        var x = a.ToString("D");
        var y = b.ToString("D");
        return string.CompareOrdinal(x, y) <= 0 ? $"{x}:{y}" : $"{y}:{x}";
    }
}

public class ChatThreadConfiguration : IEntityTypeConfiguration<ChatThread>
{
    public void Configure(EntityTypeBuilder<ChatThread> b)
    {
        // A support thread has no key. A direct thread's key is exactly what DirectKeyFor builds (migration ChatDirectKeyCheck), so one
        // pair can never get two threads through a hand-built key: two lowercase "D" format ids joined by a colon at position 37, the
        // first strictly lower under a binary collation (Latin1_General_BIN2 compares these ASCII characters as ordinal string
        // comparison does; strictly, so a user cannot be paired with themselves). DATALENGTH, not LEN, so trailing spaces count.
        // IS NOT NULL is needed: every other test is unknown for a null key, and a CHECK refuses only false.
        b.ToTable("Thread", "chat", t => t.HasCheckConstraint("CK_Thread_Kind",
            "([Kind] = N'Support' AND [DirectKey] IS NULL) OR ([Kind] = N'Direct' AND [DirectKey] IS NOT NULL"
            + $" AND DATALENGTH([DirectKey]) = {ChatThread.DirectKeyLength * 2}"
            + " AND SUBSTRING([DirectKey], 37, 1) = N':'"
            + " AND TRY_CONVERT(uniqueidentifier, LEFT([DirectKey], 36)) IS NOT NULL"
            + " AND TRY_CONVERT(uniqueidentifier, RIGHT([DirectKey], 36)) IS NOT NULL"
            + " AND [DirectKey] COLLATE Latin1_General_BIN2 = LOWER([DirectKey]) COLLATE Latin1_General_BIN2"
            + " AND LEFT([DirectKey], 36) COLLATE Latin1_General_BIN2 < RIGHT([DirectKey], 36) COLLATE Latin1_General_BIN2)"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.DirectKey).HasMaxLength(ChatThread.DirectKeyLength);
        b.Property(x => x.LastMessageAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.DirectKey }, "UX_Thread_DirectKey").IsUnique().HasFilter("[DirectKey] IS NOT NULL");
        b.HasIndex(x => x.TenantId, "UX_Thread_Support").IsUnique().HasFilter("[Kind] = N'Support'");
    }
}
