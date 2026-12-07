using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// The operator allowlist of lead sources whose consent the third-party override accepts (Plan 4 Task 8, spec 7.9 safeguard 1): one row per
/// (tenant, <see cref="LeadSourceId"/>), with who approved it, when and why. Consent from any other source stays ineligible for
/// <c>Automated</c> and <c>Marketing</c> SMS. Removing a source (ruling R12) affects future sends only; past consent rows are not changed.
/// <para>
/// Written only by the ops endpoints on the platform login: grant ReadOnly for dp_app (the consent policy reads it), INSERT and DELETE for
/// dp_platform (migration <c>CrmConsentCapturedBy</c>). IAudited, so additions and removals land in the audit trail with the operator's reason.
/// </para>
/// </summary>
public class ThirdPartyConsentSource : TenantEntity, IAudited
{
    public const int MaxApprovedByLength = 200;
    public const int MaxReasonLength = 500;

    public Guid LeadSourceId { get; set; }
    public DateTime ApprovedAt { get; set; }

    /// <summary>The approving operator's account id (subject).</summary>
    public string ApprovedBy { get; set; } = "";

    /// <summary>Why the source was approved (contract reference, indemnity acknowledgement). Free text an operator typed; no personal data.</summary>
    public string Reason { get; set; } = "";
}

public class ThirdPartyConsentSourceConfiguration : IEntityTypeConfiguration<ThirdPartyConsentSource>
{
    public void Configure(EntityTypeBuilder<ThirdPartyConsentSource> b)
    {
        b.ToTable("ThirdPartyConsentSource", "crm");
        b.Property(x => x.ApprovedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ApprovedBy).HasMaxLength(ThirdPartyConsentSource.MaxApprovedByLength);
        b.Property(x => x.Reason).HasMaxLength(ThirdPartyConsentSource.MaxReasonLength);
        b.HasOne<LeadSource>().WithMany().HasForeignKey(x => x.LeadSourceId);
        b.HasIndex(x => new { x.TenantId, x.LeadSourceId }).IsUnique().HasDatabaseName("UX_ThirdPartyConsentSource_Source");
    }
}
