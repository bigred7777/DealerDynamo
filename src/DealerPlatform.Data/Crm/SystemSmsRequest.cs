using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// An automatic reply owed to an inbound SMS that has no consent row to carry it (Task 12 fix round 1, ruling R36 M2): today the HELP
/// reply. The <c>crm.sms.system_reply</c> event carries only this row's id (no phone number in the bus); the <c>crm-system-sms</c>
/// consumer reads <see cref="To"/> here and sets <see cref="SentAt"/> after sending, so a redelivery sends nothing. One row per inbound
/// provider message (<c>UX_SystemSmsRequest_Tenant_ProviderMessageId</c>), so a provider's resend of the same HELP never replies twice.
/// Grant ReadWrite (the consumer updates <see cref="SentAt"/>; rows are never deleted). Personal data (<see cref="To"/>): never logged.
/// </summary>
public class SystemSmsRequest : TenantEntity
{
    /// <summary>The rooftop whose crm SMS number replies.</summary>
    public Guid? RooftopId { get; set; }

    /// <summary>E.164 recipient (the inbound sender).</summary>
    public string To { get; set; } = "";

    /// <summary><c>help</c> (see <c>SystemSmsKinds</c>).</summary>
    public string Kind { get; set; } = "";

    /// <summary>The provider's id of the inbound message that asked for it.</summary>
    public string ProviderMessageId { get; set; } = "";

    public DateTime? SentAt { get; set; }
}

public class SystemSmsRequestConfiguration : IEntityTypeConfiguration<SystemSmsRequest>
{
    public void Configure(EntityTypeBuilder<SystemSmsRequest> b)
    {
        b.ToTable("SystemSmsRequest", "crm");
        b.Property(x => x.To).HasMaxLength(32);
        b.Property(x => x.Kind).HasMaxLength(32);
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.ProviderMessageId }).IsUnique().HasDatabaseName("UX_SystemSmsRequest_Tenant_ProviderMessageId");
    }
}
