using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Appointment : RooftopEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public AppointmentType Type { get; set; }
    public DateTime ScheduledStart { get; set; }
    public DateTime ScheduledEnd { get; set; }
    public Guid? UserId { get; set; }
    public AppointmentStatus Status { get; set; }
    public string? Notes { get; set; }
    /// <summary>
    /// When the reminder job is due (UTC, Plan 3 Task 15): <c>ScheduledStart − AppointmentReminderHours</c>, or the quiet-hours deferral.
    /// Null when no reminder is scheduled (its time had passed, or the appointment is finished). The job compares against it.
    /// </summary>
    public DateTime? ReminderDueAt { get; set; }
    /// <summary>When the reminder was queued (UTC); set in the same transaction as the message, so a rerun of the job skips it. A reschedule clears it.</summary>
    public DateTime? ReminderSentAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class AppointmentConfiguration : IEntityTypeConfiguration<Appointment>
{
    public void Configure(EntityTypeBuilder<Appointment> b)
    {
        b.ToTable("Appointment", "crm", t =>
            t.HasCheckConstraint("CK_Appointment_Times", "[ScheduledEnd] >= [ScheduledStart]"));
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.ScheduledStart).HasColumnType("datetime2(3)");
        b.Property(x => x.ScheduledEnd).HasColumnType("datetime2(3)");
        b.Property(x => x.ReminderDueAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ReminderSentAt).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ScheduledStart });
        // The per-user overlap check (Task 15 fix round 1).
        b.HasIndex(x => new { x.TenantId, x.UserId, x.ScheduledStart });
        // The manager dashboard counts appointments set (created) in a range at a rooftop (Plan 3 Task 17).
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.CreatedAt });
    }
}
