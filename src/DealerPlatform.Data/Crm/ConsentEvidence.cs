using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// Proof of a third-party lead's consent (Plan 4 Task 8, spec 7.9 safeguard 2): the disclosure text the consumer saw, when they agreed, and an
/// IP address or a third-party consent-certificate reference (at least one: <c>CK_ConsentEvidence_Proof</c>), for one
/// <see cref="ContactConsent"/> (<see cref="ConsentId"/>, composite tenant FK; one evidence row per consent). <see cref="LeadSourceId"/> is the
/// lead source the consent came from, which the operator allowlist (<see cref="ThirdPartyConsentSource"/>) is checked against.
/// <para>
/// Written once by ADF lead intake (<c>LeadProcessor</c>) and never changed (ruling R12): grant ReadInsert, no ISoftDeletable. Not IAudited:
/// it is itself the record, and its IP address and disclosure text are personal data that need not be copied into the audit trail. Never
/// logged.
/// </para>
/// </summary>
public class ConsentEvidence : TenantEntity
{
    public const int MaxDisclosureLength = 2000;
    public const int MaxIpAddressLength = 45;
    public const int MaxCertificateRefLength = 200;

    public Guid ConsentId { get; set; }

    /// <summary>The disclosure text the consumer was shown (at most <see cref="MaxDisclosureLength"/> characters).</summary>
    public string DisclosureText { get; set; } = "";

    /// <summary>When the consumer agreed (UTC), as the lead provider reported it.</summary>
    public DateTime CapturedAt { get; set; }

    /// <summary>The consumer's IP address (IPv4 or IPv6 text), or null.</summary>
    public string? IpAddress { get; set; }

    /// <summary>A third-party consent-certificate reference (for example a certificate id), or null.</summary>
    public string? CertificateRef { get; set; }

    public Guid LeadSourceId { get; set; }
}

public class ConsentEvidenceConfiguration : IEntityTypeConfiguration<ConsentEvidence>
{
    public void Configure(EntityTypeBuilder<ConsentEvidence> b)
    {
        b.ToTable("ConsentEvidence", "crm", t =>
            t.HasCheckConstraint("CK_ConsentEvidence_Proof", "[IpAddress] IS NOT NULL OR [CertificateRef] IS NOT NULL"));
        b.Property(x => x.DisclosureText).HasMaxLength(ConsentEvidence.MaxDisclosureLength);
        b.Property(x => x.IpAddress).HasMaxLength(ConsentEvidence.MaxIpAddressLength);
        b.Property(x => x.CertificateRef).HasMaxLength(ConsentEvidence.MaxCertificateRefLength);
        b.Property(x => x.CapturedAt).HasColumnType("datetime2(3)");
        b.HasOne<ContactConsent>().WithMany().HasForeignKey(x => x.ConsentId);
        b.HasOne<LeadSource>().WithMany().HasForeignKey(x => x.LeadSourceId);
        b.HasIndex(x => new { x.TenantId, x.ConsentId }).IsUnique().HasDatabaseName("UX_ConsentEvidence_Consent");
    }
}
