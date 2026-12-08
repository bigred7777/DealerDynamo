using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// A unit's email slug (Plan 4 Task 13, spec 7.8): the dealer group's (<see cref="RooftopId"/> null) names its sending subdomain
/// <c>{tenantSlug}.{shared parent domain}</c>; a rooftop's is the local part of its From address <c>{rooftopSlug}@...</c>. Lower-case
/// <c>[a-z0-9-]</c>, 1 to <see cref="MaxSlugLength"/> characters, no leading or trailing hyphen (CHECK). Written once, at first use, and never
/// changed (manifest ReadInsert: dp_app cannot update it), so a renamed tenant or rooftop keeps its addresses and DNS names.
/// <para>
/// Unique: one slug per unit (<c>UX_MessagingSlug_Unit</c>, unfiltered so the group's NULL rooftop counts once); a tenant slug platform-wide
/// (<c>UX_MessagingSlug_TenantSlug</c>, filtered <c>RooftopId IS NULL</c>: the index spans every tenant whatever RLS lets a session see, so a
/// collision surfaces as a unique violation and the writer tries the next numeric suffix); a rooftop slug within its tenant
/// (<c>UX_MessagingSlug_RooftopSlug</c>). Not personal data. IAudited.
/// </para>
/// </summary>
public class MessagingSlug : TenantEntity, IAudited
{
    public const int MaxSlugLength = 40;

    /// <summary>Null for the dealer group; otherwise the rooftop (composite FK (TenantId, RooftopId) → Rooftop).</summary>
    public Guid? RooftopId { get; set; }

    public string Slug { get; set; } = "";
}

public class MessagingSlugConfiguration : IEntityTypeConfiguration<MessagingSlug>
{
    public void Configure(EntityTypeBuilder<MessagingSlug> b)
    {
        b.ToTable("MessagingSlug", "integration", t => t.HasCheckConstraint("CK_MessagingSlug_Slug",
            "LEN([Slug]) BETWEEN 1 AND 40 AND [Slug] NOT LIKE '%[^a-z0-9-]%' COLLATE Latin1_General_BIN2 AND [Slug] NOT LIKE '-%' AND [Slug] NOT LIKE '%-'"));
        b.Property(x => x.Slug).HasMaxLength(MessagingSlug.MaxSlugLength);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        // Unfiltered on purpose (as UX_MessagingOnboarding_Step): the group's NULL rooftop is one value.
        b.HasIndex(x => new { x.TenantId, x.RooftopId }).IsUnique().HasFilter(null).HasDatabaseName("UX_MessagingSlug_Unit");
        b.HasIndex(x => x.Slug).IsUnique().HasFilter("[RooftopId] IS NULL").HasDatabaseName("UX_MessagingSlug_TenantSlug");
        b.HasIndex(x => new { x.TenantId, x.Slug }).IsUnique().HasFilter("[RooftopId] IS NOT NULL").HasDatabaseName("UX_MessagingSlug_RooftopSlug");
    }
}
