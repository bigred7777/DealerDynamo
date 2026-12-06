using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// A rooftop's inbound endpoint: an email address for ADF lead mail, an SMS number or a provider webhook key. Replaces the spec's
/// InboundEmailAddress. <see cref="Address"/> is stored normalised (CHECK): lower-case for every kind, and E.164 (+digits) for Sms.
/// Trigger integration.trg_InboundAddress_Route mirrors active rows into integration.InboundRoute; lookups go through
/// integration.usp_ResolveInbound. Platform-assigned (ruling R14): dp_app may only read this table; writes go through
/// integration.usp_AssignInboundAddress / usp_RetireInboundAddress (dp_platform only).
/// </summary>
public class InboundAddress : RooftopEntity, ISoftDeletable
{
    public InboundAddressKind Kind { get; set; }
    public string Address { get; set; } = "";
    /// <summary>What arrives here: <c>leads</c> (ADF lead intake) or <c>crm</c> (CRM conversations); free text (nvarchar(40)), see Crm InboundPurposes.</summary>
    public string Purpose { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class InboundAddressConfiguration : IEntityTypeConfiguration<InboundAddress>
{
    public void Configure(EntityTypeBuilder<InboundAddress> b)
    {
        b.ToTable("InboundAddress", "integration", t =>
        {
            t.HasTrigger("trg_InboundAddress_Route");
            // Binary collation: the database default is case-insensitive, which would make a LOWER() comparison always true.
            t.HasCheckConstraint("CK_InboundAddress_Address_Normalised",
                "[Address] = LOWER([Address]) COLLATE Latin1_General_100_BIN2 AND LEN([Address]) > 0 " +
                "AND ([Kind] <> N'Sms' OR ([Address] LIKE N'+[1-9]%' AND SUBSTRING([Address], 2, 40) NOT LIKE N'%[^0-9]%'))");
        });
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Address).HasMaxLength(320);
        b.Property(x => x.Purpose).HasMaxLength(40);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.Kind, x.Address }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
