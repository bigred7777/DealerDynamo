using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A time-limited, reasoned impersonation session (Plan 5 Task 6): while live, the operator who started it may make writes as the tenant,
/// but only on endpoints marked for it (<c>ImpersonatedWriteMetadata</c>), with the session's id in <c>X-Impersonation-Session</c> beside
/// <c>X-Impersonate-Tenant</c>. Live means <see cref="EndedAt"/> null and <see cref="ExpiresAt"/> in the future; <see cref="ExpiresAt"/> is
/// never more than 8 hours after <see cref="StartedAt"/> (also a CHECK constraint). Tenant-scoped (RLS); written and read only by the ops
/// endpoints and the API's session check, on the platform login, as the tenant. Not <c>IAudited</c>: start, renew and end write their own
/// <c>Ops:</c> audit rows (with <see cref="Reason"/> in the audit row's Reason column). <see cref="Reason"/> is free text staff typed: it is
/// audited, never logged.
/// </summary>
public class ImpersonationSession : TenantEntity
{
    public const int MaxOperatorSubjectLength = 200;
    public const int MaxReasonLength = 500;

    /// <summary>The account id (name identifier claim) of the operator who started the session; only they may use or renew it.</summary>
    public string OperatorSubject { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTime StartedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? EndedAt { get; set; }
}

public class ImpersonationSessionConfiguration : IEntityTypeConfiguration<ImpersonationSession>
{
    public void Configure(EntityTypeBuilder<ImpersonationSession> b)
    {
        b.ToTable("ImpersonationSession", "platform", t =>
        {
            t.HasCheckConstraint("CK_ImpersonationSession_Expiry", "[ExpiresAt] > [StartedAt] AND [ExpiresAt] <= DATEADD(HOUR, 8, [StartedAt])");
            t.HasCheckConstraint("CK_ImpersonationSession_Reason", "LEN([Reason]) >= 1");
            t.HasCheckConstraint("CK_ImpersonationSession_Ended", "[EndedAt] IS NULL OR [EndedAt] >= [StartedAt]");
        });
        b.Property(x => x.OperatorSubject).HasMaxLength(ImpersonationSession.MaxOperatorSubjectLength);
        b.Property(x => x.Reason).HasMaxLength(ImpersonationSession.MaxReasonLength);
        b.Property(x => x.StartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ExpiresAt).HasColumnType("datetime2(3)");
        b.Property(x => x.EndedAt).HasColumnType("datetime2(3)");
    }
}
