using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// A tenant's (or, with <see cref="RooftopId"/>, one rooftop's) messaging provider account (Plan 4 Task 5, spec 7.3): the provider, the
/// channel, non-secret <see cref="ConfigJson"/> (subaccount SID, messaging service SID, subuser name, region...) and the state of its secret.
/// A rooftop row overrides the tenant row. At most one <see cref="ProviderConnectionStatus.Active"/> connection per (tenant,
/// rooftop-or-tenant, channel) (filtered unique index <c>UX_ProviderConnection_Active</c>).
/// <para>
/// The secret itself is never here: it lives in <c>integration.ProviderConnectionSecret</c> (ProcOnly, envelope-encrypted), and this row
/// carries only <see cref="SecretVersion"/> (0 = no secret yet), <see cref="SecretHint"/> (the last 4 of the primary secret, or
/// <c>****</c>), <see cref="SecretSetAt"/> and <see cref="SecretSetBy"/>. Those are audited (spec: "audit records the hint and version
/// change"); the secret never is. IAudited; grant ReadWrite (rows are disabled, never deleted).
/// </para>
/// <para>
/// Not to be confused with <see cref="IntegrationConnection"/> (DMS/lead-provider integrations that reference an external secret store).
/// </para>
/// </summary>
public class ProviderConnection : TenantEntity, IAudited
{
    public const int MaxConfigJsonLength = 4000;
    public const int MaxLastErrorLength = 500;
    public const int MaxSecretHintLength = 8;
    public const int MaxSecretSetByLength = 200;

    /// <summary>Null for the tenant default; set for one rooftop's override. Composite FK (TenantId, RooftopId) → Rooftop.</summary>
    public Guid? RooftopId { get; set; }
    public ProviderKind Provider { get; set; }
    public ProviderChannel Channel { get; set; }
    public ConnectionOwnership Ownership { get; set; }

    /// <summary>A JSON object of non-secret settings (at most <see cref="MaxConfigJsonLength"/> characters; no secret-looking keys).</summary>
    public string ConfigJson { get; set; } = "{}";
    public ProviderConnectionStatus Status { get; set; }
    public DateTime? LastVerifiedAt { get; set; }

    /// <summary>A provider error code or short reason; never a credential, never personal data.</summary>
    public string? LastError { get; set; }

    /// <summary>The current secret's version (<c>integration.ProviderConnectionSecret.Version</c>); 0 while no secret has been set.</summary>
    public int SecretVersion { get; set; }
    public string? SecretHint { get; set; }
    public DateTime? SecretSetAt { get; set; }

    /// <summary>Who set the current secret: the operator's account id, or a system name for provisioning.</summary>
    public string? SecretSetBy { get; set; }
}

public class ProviderConnectionConfiguration : IEntityTypeConfiguration<ProviderConnection>
{
    public void Configure(EntityTypeBuilder<ProviderConnection> b)
    {
        b.ToTable("ProviderConnection", "integration", t =>
        {
            t.HasCheckConstraint("CK_ProviderConnection_SecretVersion", "[SecretVersion] >= 0");
            t.HasCheckConstraint("CK_ProviderConnection_ConfigJson", "ISJSON([ConfigJson]) = 1 AND LEFT(LTRIM([ConfigJson]), 1) = N'{'");
        });
        b.Property(x => x.Provider).AsStringEnum();
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Ownership).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.ConfigJson).HasMaxLength(ProviderConnection.MaxConfigJsonLength);
        b.Property(x => x.LastVerifiedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.LastError).HasMaxLength(ProviderConnection.MaxLastErrorLength);
        b.Property(x => x.SecretHint).HasMaxLength(ProviderConnection.MaxSecretHintLength);
        b.Property(x => x.SecretSetAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SecretSetBy).HasMaxLength(ProviderConnection.MaxSecretSetByLength);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        // One active connection per (tenant, rooftop-or-tenant, channel): SQL Server's unique index treats NULL RooftopIds as equal.
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Channel }, "UX_ProviderConnection_Active").IsUnique().HasFilter("[Status] = N'Active'");
    }
}
