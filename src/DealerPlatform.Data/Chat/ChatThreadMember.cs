using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Chat;

/// <summary>
/// A user's place in a chat thread: <see cref="LastReadSeq"/> is the sequence of the newest message the user has read. One row per
/// (thread, user). Manifest ReadWrite (no delete). Not audited.
/// </summary>
public class ChatThreadMember : TenantEntity
{
    public Guid ThreadId { get; set; }
    public Guid UserId { get; set; }
    public long LastReadSeq { get; set; }
}

public class ChatThreadMemberConfiguration : IEntityTypeConfiguration<ChatThreadMember>
{
    public void Configure(EntityTypeBuilder<ChatThreadMember> b)
    {
        b.ToTable("ThreadMember", "chat");
        b.HasOne<ChatThread>().WithMany().HasForeignKey(x => x.ThreadId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.ThreadId, x.UserId }, "UX_ThreadMember_Thread_User").IsUnique();
    }
}
