using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// What a rooftop sends from (Plan 4 Task 5, spec 7.3): an E.164 number (Sms) or a from-address (Email) on a <see cref="ProviderConnection"/>.
/// At most one default per (tenant, rooftop, channel) (filtered unique index <c>UX_ProviderSender_Default</c>). IAudited; grant ReadWrite
/// (senders are disabled, never deleted). <see cref="Address"/> is the dealer's business number or address, not a customer's.
/// </summary>
public class ProviderSender : RooftopEntity, IAudited
{
    public const int MaxAddressLength = 320;

    public Guid ConnectionId { get; set; }
    public ProviderChannel Channel { get; set; }
    public string Address { get; set; } = "";
    public bool IsDefault { get; set; }
    public ProviderSenderStatus Status { get; set; }
}

public class ProviderSenderConfiguration : IEntityTypeConfiguration<ProviderSender>
{
    public void Configure(EntityTypeBuilder<ProviderSender> b)
    {
        b.ToTable("ProviderSender", "integration");
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.Address).HasMaxLength(ProviderSender.MaxAddressLength);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<ProviderConnection>().WithMany().HasForeignKey(x => x.ConnectionId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Channel }, "UX_ProviderSender_Default").IsUnique().HasFilter("[IsDefault] = 1");
    }
}
