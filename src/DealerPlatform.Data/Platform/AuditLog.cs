using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class AuditLog : TenantEntity
{
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public string Action { get; set; } = "";
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
    public Guid? UserId { get; set; }
    public string? IpAddress { get; set; }
    public DateTime At { get; set; }

    /// <summary>The acting tier (<see cref="Auditing.AuditActor.Tier"/>) when the writer set one; null otherwise (Plan 4 Task 3).</summary>
    public string? ActorTier { get; set; }

    /// <summary>Why (<see cref="Auditing.AuditActor.Reason"/>); required by the settings service for operator writes.</summary>
    public string? Reason { get; set; }

    /// <summary>The impersonating operator's account id when the row was written by an impersonated request (Plan 5 Task 6); null otherwise.</summary>
    public string? OperatorSubject { get; set; }

    /// <summary>The impersonation session the request ran under (Plan 5 Task 6: a scoped write); null otherwise.</summary>
    public Guid? ImpersonationSessionId { get; set; }
}

public class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> b)
    {
        b.ToTable("AuditLog", "platform", t =>
        {
            t.HasCheckConstraint("CK_AuditLog_BeforeJson", "[BeforeJson] IS NULL OR ISJSON([BeforeJson]) = 1");
            t.HasCheckConstraint("CK_AuditLog_AfterJson", "[AfterJson] IS NULL OR ISJSON([AfterJson]) = 1");
        });
        b.Property(x => x.EntityType).HasMaxLength(200);
        b.Property(x => x.Action).HasMaxLength(32);
        b.Property(x => x.BeforeJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.AfterJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.IpAddress).HasMaxLength(45);
        b.Property(x => x.At).HasColumnType("datetime2(3)");
        b.Property(x => x.ActorTier).HasMaxLength(Auditing.AuditActor.MaxTierLength);
        b.Property(x => x.Reason).HasMaxLength(Auditing.AuditActor.MaxReasonLength);
        b.Property(x => x.OperatorSubject).HasMaxLength(ImpersonationSession.MaxOperatorSubjectLength);
        b.HasIndex(x => new { x.TenantId, x.EntityType, x.EntityId, x.At });
    }
}
