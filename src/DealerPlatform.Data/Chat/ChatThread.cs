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
        b.ToTable("Thread", "chat", t => t.HasCheckConstraint("CK_Thread_Kind",
            // IS NOT NULL is needed: LEN(NULL) = 73 is unknown, and a CHECK refuses only false.
            $"([Kind] = N'Support' AND [DirectKey] IS NULL) OR ([Kind] = N'Direct' AND [DirectKey] IS NOT NULL AND LEN([DirectKey]) = {ChatThread.DirectKeyLength})"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.DirectKey).HasMaxLength(ChatThread.DirectKeyLength);
        b.Property(x => x.LastMessageAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.DirectKey }, "UX_Thread_DirectKey").IsUnique().HasFilter("[DirectKey] IS NOT NULL");
        b.HasIndex(x => x.TenantId, "UX_Thread_Support").IsUnique().HasFilter("[Kind] = N'Support'");
    }
}
