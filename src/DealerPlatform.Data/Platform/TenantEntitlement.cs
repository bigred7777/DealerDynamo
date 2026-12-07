using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A contract entitlement (Plan 4 Task 4, spec 7.5/7.9): what a tenant (or, with <see cref="RooftopId"/>, one rooftop) has bought, as
/// a typed value for a key of <c>EntitlementCatalog</c>, effective over the half-open period [<see cref="EffectiveFrom"/>,
/// <see cref="EffectiveTo"/>) (null end: open-ended). For a key at an instant the rooftop row whose period contains it wins, then the
/// tenant row, then the catalog default. Periods of one (tenant, rooftop-or-null, key) never overlap (checked by
/// <c>EntitlementService</c> under an app lock).
/// <para>
/// Operator-only: dp_app may only read the table (manifest <c>ReadOnly</c>); the platform login (dp_platform, the ops endpoints) may
/// INSERT and UPDATE only <see cref="EffectiveTo"/> (and the update stamps). Nobody deletes: an entitlement is ended, never removed,
/// and its terms (key, value, start, contract reference, reason) never change. <see cref="Reason"/> is the grant's reason (spec 7.9:
/// the indemnity acknowledgement); the reason for an end goes to the audit row.
/// </para>
/// </summary>
public class TenantEntitlement : TenantEntity, IAudited
{
    public const int MaxKeyLength = 100;
    public const int MaxValueLength = 100;
    public const int MaxContractRefLength = 100;
    public const int MaxReasonLength = 500;

    /// <summary>Null for the tenant-wide entitlement; set for one rooftop's. Composite FK (TenantId, RooftopId) → Rooftop.</summary>
    public Guid? RooftopId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTime EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public string ContractRef { get; set; } = "";
    public string Reason { get; set; } = "";
}

public class TenantEntitlementConfiguration : IEntityTypeConfiguration<TenantEntitlement>
{
    public void Configure(EntityTypeBuilder<TenantEntitlement> b)
    {
        b.ToTable("TenantEntitlement", "platform", t =>
            t.HasCheckConstraint("CK_TenantEntitlement_Period", "[EffectiveTo] IS NULL OR [EffectiveTo] >= [EffectiveFrom]"));
        b.Property(x => x.Key).HasMaxLength(TenantEntitlement.MaxKeyLength);
        b.Property(x => x.Value).HasMaxLength(TenantEntitlement.MaxValueLength);
        b.Property(x => x.ContractRef).HasMaxLength(TenantEntitlement.MaxContractRefLength);
        b.Property(x => x.Reason).HasMaxLength(TenantEntitlement.MaxReasonLength);
        b.Property(x => x.EffectiveFrom).HasColumnType("datetime2(3)");
        b.Property(x => x.EffectiveTo).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.Key, x.RooftopId, x.EffectiveFrom }, "IX_TenantEntitlement_Tenant_Key_Rooftop_From");
    }
}
