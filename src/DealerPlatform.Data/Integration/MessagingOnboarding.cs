using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// The onboarding tracks (Plan 4 Task 10, spec 7.7). Each runs per unit: <see cref="SmsBrand"/> per brand unit (the dealer group, or a rooftop
/// with its own EIN), <see cref="SmsRooftop"/> per rooftop, <see cref="EmailGroup"/> per dealer group, <see cref="EmailRooftopDomain"/> per rooftop
/// that sends from its own domain, <see cref="EmailGroupDomain"/> (Plan 4 Task 13) per dealer group that sends from its own domain. Stored as
/// its name (nvarchar(32)), so new members may be added at the end.
/// </summary>
public enum OnboardingTrack { SmsBrand, SmsRooftop, EmailGroup, EmailRooftopDomain, EmailGroupDomain }

/// <summary>A step's state (spec 7.7). A step with no row is <see cref="NotStarted"/>. Provider rejections set <see cref="ActionRequired"/>.</summary>
public enum OnboardingStepStatus { NotStarted, InProgress, WaitingOnProvider, ActionRequired, Done, Failed }

/// <summary>
/// One onboarding step of one unit (Plan 4 Task 10, spec 7.7): <see cref="Track"/>, the unit's <see cref="RooftopId"/> (null for the dealer group;
/// for <see cref="OnboardingTrack.SmsBrand"/> a rooftop id makes that rooftop a separate-EIN brand unit), the <see cref="Step"/> name (the
/// fixed strings of <c>OnboardingSteps</c> in the CRM) and its <see cref="Status"/>. Rows are created lazily: a missing row means
/// <see cref="OnboardingStepStatus.NotStarted"/>. Unique per (tenant, track, rooftop-or-group, step); SQL Server's unique index treats the
/// group's NULL rooftop as one value.
/// <para>
/// <see cref="UpdatedByName"/> is who set the step (an operator account id, or a system name such as a provisioning job). The brief names it
/// <c>UpdatedBy</c>, but <see cref="Entity.UpdatedBy"/> already exists (the signed-in user's id, filled on save) and <see cref="Entity.UpdatedAt"/>
/// is the base's. <see cref="LastError"/> is a provider reason code or short message, at most 500 characters, never personal data or credential
/// text. IAudited; grant ReadWriteDelete (later tasks provision from the app; reverting a rooftop brand unit deletes its rows). A rooftop is its
/// own brand unit only once its <c>SmsBrand/business-profile</c> row is Done.
/// </para>
/// </summary>
public class MessagingOnboarding : TenantEntity, IAudited
{
    public const int MaxStepLength = 64;
    public const int MaxProviderRefLength = 200;
    public const int MaxLastErrorLength = 500;
    public const int MaxUpdatedByNameLength = 200;

    public OnboardingTrack Track { get; set; }

    /// <summary>Null for the dealer group's unit; otherwise the rooftop (composite FK (TenantId, RooftopId) → Rooftop).</summary>
    public Guid? RooftopId { get; set; }

    public string Step { get; set; } = "";
    public OnboardingStepStatus Status { get; set; }

    /// <summary>The provider's id for what the step created (brand SID, campaign id, subuser name...).</summary>
    public string? ProviderRef { get; set; }

    /// <summary>The latest provider reason code or short error; never personal data or credentials.</summary>
    public string? LastError { get; set; }

    /// <summary>Who set the step last: an operator account id or a system name.</summary>
    public string UpdatedByName { get; set; } = "";

    /// <summary>
    /// Plan 4 Task 14: small, non-secret facts about what the step created, as one JSON object (nvarchar(max), CHECK ISJSON), null when there are
    /// none. Today only the <c>SmsBrand/campaign</c> step uses it: <c>throughputPerMinute</c>, the campaign's registered throughput (from Twilio's
    /// MPS, or set by an operator), which paces SMS campaigns. Never personal data or credentials.
    /// </summary>
    public string? ConfigJson { get; set; }
}

public class MessagingOnboardingConfiguration : IEntityTypeConfiguration<MessagingOnboarding>
{
    public void Configure(EntityTypeBuilder<MessagingOnboarding> b)
    {
        b.ToTable("MessagingOnboarding", "integration", t => t.HasCheckConstraint("CK_MessagingOnboarding_ConfigJson", "ISJSON([ConfigJson]) = 1"));
        b.Property(x => x.ConfigJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.Track).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.Step).HasMaxLength(MessagingOnboarding.MaxStepLength);
        b.Property(x => x.ProviderRef).HasMaxLength(MessagingOnboarding.MaxProviderRefLength);
        b.Property(x => x.LastError).HasMaxLength(MessagingOnboarding.MaxLastErrorLength);
        b.Property(x => x.UpdatedByName).HasMaxLength(MessagingOnboarding.MaxUpdatedByNameLength);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        // Unfiltered on purpose: EF would filter out NULL RooftopIds by default, which would let the group's unit have duplicate steps. SQL Server's
        // unique index treats the NULLs as equal.
        b.HasIndex(x => new { x.TenantId, x.Track, x.RooftopId, x.Step }).IsUnique().HasFilter(null).HasDatabaseName("UX_MessagingOnboarding_Step");
    }
}

/// <summary>
/// A brand unit's business profile for 10DLC registration (Plan 4 Task 10, spec 7.7), 1:1 with the unit's <c>business-profile</c>
/// <see cref="MessagingOnboarding"/> row (<see cref="OnboardingId"/>).
/// <para>
/// The legal name and website are plain columns: they are the business's public registration details (on the EIN letter, state filings and
/// the brand's own website, and shown to carriers by TCR), and operators need them readable to correct a rejection. The EIN, the business
/// address (Plan 4 Task 12, ruling: never in plain columns) and the authorized contact's name, email and phone are stored together as one JSON
/// document in <see cref="PiiEncrypted"/>, encrypted with purpose <c>integration.MessagingOnboarding.BusinessProfile</c> and bound to the
/// onboarding row's id (AAD row id = <see cref="OnboardingId"/>). One blob rather than one column per field: a single purpose would let
/// same-row ciphertexts be swapped between columns undetected, and they are always read together. Byte-array columns never reach the audit
/// trail; the blob is read only through the CRM's onboarding service, which audits <c>Read:BusinessProfile</c>. IAudited; grant ReadWriteDelete
/// (deleted with a reverted rooftop brand unit).
/// </para>
/// </summary>
public class MessagingBusinessProfile : TenantEntity, IAudited
{
    public const int MaxLegalNameLength = 200;
    public const int MaxStreetLength = 200;
    public const int MaxCityLength = 200;
    public const int MaxPostalCodeLength = 10;
    public const int MaxWebsiteLength = 200;

    /// <summary>The brand unit's <c>business-profile</c> step row; also the AAD row id of <see cref="PiiEncrypted"/>.</summary>
    public Guid OnboardingId { get; set; }

    public string LegalName { get; set; } = "";
    public string? Website { get; set; }

    /// <summary>EIN, address and contact (JSON), envelope ciphertext under the tenant's data key.</summary>
    public byte[] PiiEncrypted { get; set; } = [];
    public string EncryptionKeyId { get; set; } = "";
}

public class MessagingBusinessProfileConfiguration : IEntityTypeConfiguration<MessagingBusinessProfile>
{
    public void Configure(EntityTypeBuilder<MessagingBusinessProfile> b)
    {
        b.ToTable("MessagingBusinessProfile", "integration");
        b.Property(x => x.LegalName).HasMaxLength(MessagingBusinessProfile.MaxLegalNameLength);
        b.Property(x => x.Website).HasMaxLength(MessagingBusinessProfile.MaxWebsiteLength);
        b.Property(x => x.PiiEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.HasOne<MessagingOnboarding>().WithMany().HasForeignKey(x => x.OnboardingId);
        b.HasIndex(x => new { x.TenantId, x.OnboardingId }).IsUnique().HasDatabaseName("UX_MessagingBusinessProfile_Onboarding");
    }
}
