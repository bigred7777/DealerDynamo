using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class OutboxMessage : TenantEntity
{
    public string Type { get; set; } = "";
    public string RoutingKey { get; set; } = "";
    public Guid? RooftopId { get; set; }
    public Guid CorrelationId { get; set; }
    public string PayloadJson { get; set; } = "";
    public DateTime OccurredAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public int Attempts { get; set; }

    /// <summary>Set by the relay when <see cref="Attempts"/> reaches its maximum: the row leaves the undispatched index and is never selected again.</summary>
    public DateTime? PoisonedAt { get; set; }
}

public class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.ToTable("OutboxMessage", "platform", t =>
            t.HasCheckConstraint("CK_OutboxMessage_PayloadJson", "ISJSON([PayloadJson]) = 1"));
        b.Property(x => x.Type).HasMaxLength(200);
        b.Property(x => x.RoutingKey).HasMaxLength(200);
        b.Property(x => x.PayloadJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.OccurredAt).HasColumnType("datetime2(3)");
        b.Property(x => x.DispatchedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.PoisonedAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => x.OccurredAt).HasDatabaseName("IX_Outbox_Undispatched").HasFilter("[DispatchedAt] IS NULL AND [PoisonedAt] IS NULL");
    }
}
