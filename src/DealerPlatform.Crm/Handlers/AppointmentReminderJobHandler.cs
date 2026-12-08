using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.AppointmentReminderJob"/> (refId = <c>crm.Appointment</c> id, Plan 3 Task 15): sends the appointment's
/// reminder. Runs inside <c>SchedulerHost</c>'s transaction (which saves and commits). Stateless.
/// <list type="number">
/// <item><b>Guard.</b> The appointment is re-read with UPDLOCK (held to commit), so two runs of the job take turns. Nothing happens
/// unless it still exists (not deleted), is <c>Scheduled</c> or <c>Confirmed</c>, has a <c>ReminderDueAt</c> and no
/// <c>ReminderSentAt</c> (the send is idempotent across reruns). An early run (the scheduler claims by the database clock, this compares
/// with the app clock) reschedules the job at <c>ReminderDueAt</c> and returns. Once the appointment has started a reminder is
/// pointless: <c>ReminderDueAt</c> is cleared and nothing is sent.</item>
/// <item><b>SMS first</b> to the customer's primary phone (else any), purpose <c>Transactional</c>, through
/// <see cref="MessageService.QueueAsync"/> (which applies <see cref="ConsentPolicy"/>). Refused only by quiet hours
/// (<c>Deferred</c>) → <c>ReminderDueAt</c> and the job move to the allowed instant; no email instead. Refused for any other reason (no
/// opt-in, opted out, no phone, no sender number) → email.</item>
/// <item><b>Email</b> to the primary address (else any), purpose <c>Transactional</c>. Refused (opted out, no address, no sender) →
/// nothing is sent; the reason slugs are logged.</item>
/// <item><b>Text.</b> The template named by the <see cref="TemplateSettingKey"/> setting (rooftop row, then tenant) when it exists, is
/// not deleted, is for the channel being used and is tenant-wide or this rooftop's; otherwise <see cref="BuiltInText"/> (email subject
/// <see cref="EmailSubject"/>). <c>{{appointment.start}}</c> is this appointment's start in rooftop-local time,
/// <see cref="TemplateRenderer.ReminderFormat"/>.</item>
/// <item><b>Not a response.</b> Sent with <c>CountsAsResponse = false</c>: a reminder never records a lead's first response or cancels
/// its SLA job (fix round 1, I1).</item>
/// <item><b>Sent.</b> <c>ReminderSentAt</c> = now on the tracked row, committed by the host with the queued message.</item>
/// </list>
/// Logs ids, channels and reason slugs only.
/// </summary>
public sealed partial class AppointmentReminderJobHandler(
    MessageService messages, ITenantSettingsCache settings, TimeProvider time, ILogger<AppointmentReminderJobHandler> logger) : IScheduledJobHandler
{
    public const string TemplateSettingKey = DealerPlatform.Settings.SettingKeys.AppointmentReminderTemplateId;
    public const string BuiltInText = "Reminder: your appointment at {{rooftop.name}} is {{appointment.start}}.";
    public const string EmailSubject = "Appointment reminder";

    public string Kind => CrmEvents.AppointmentReminderJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The reminder job needs a tenant context.");
        var appointment = await db.Set<Appointment>()
            .FromSql($"SELECT * FROM crm.Appointment WITH (UPDLOCK, ROWLOCK) WHERE Id = {job.RefId}")
            .SingleOrDefaultAsync(ct);
        if (appointment is not { Status: AppointmentStatus.Scheduled or AppointmentStatus.Confirmed, ReminderDueAt: { } due, ReminderSentAt: null })
        {
            LogNothingToDo(logger, job.RefId);
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var jobs = new SqlJobScheduler(db);
        if (now < due)
        {
            await jobs.ScheduleAsync(Kind, appointment.Id, due, ct);
            LogNotDue(logger, appointment.Id);
            return;
        }

        if (now >= appointment.ScheduledStart)
        {
            appointment.ReminderDueAt = null;
            LogTooLate(logger, appointment.Id);
            return;
        }

        var snapshot = await settings.GetAsync(tenantId, ct);
        Guid? templateId = Guid.TryParse(snapshot.Setting(TemplateSettingKey, appointment.RooftopId), out var parsed) ? parsed : null;
        var rooftops = new HashSet<Guid> { appointment.RooftopId };

        string smsReason;
        var phone = await db.Set<CustomerPhone>().AsNoTracking().Where(p => p.CustomerId == appointment.CustomerId)
            .OrderByDescending(p => p.IsPrimary).ThenBy(p => p.Id).Select(p => p.Number).FirstOrDefaultAsync(ct);
        if (phone is null)
        {
            smsReason = "no-phone";
        }
        else
        {
            var sms = await messages.QueueAsync(db, await InputAsync(db, appointment, ContactChannel.Sms, phone, templateId, ct),
                MessagePurpose.Transactional, rooftops, ct);
            switch (sms)
            {
                case { Outcome: QueueOutcome.Queued }:
                    Sent(appointment, ContactChannel.Sms, sms.MessageId, now);
                    return;
                case { Outcome: QueueOutcome.Deferred, NotBeforeUtc: { } notBefore }:
                    // Quiet hours only: wait for the allowed time rather than switching to email.
                    appointment.ReminderDueAt = notBefore;
                    await jobs.ScheduleAsync(Kind, appointment.Id, notBefore, ct);
                    LogDeferred(logger, appointment.Id, notBefore);
                    return;
                default:
                    smsReason = Reason(sms);
                    break;
            }
        }

        string emailReason;
        var email = await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.CustomerId == appointment.CustomerId)
            .OrderByDescending(e => e.IsPrimary).ThenBy(e => e.Id).Select(e => e.Address).FirstOrDefaultAsync(ct);
        if (email is null)
        {
            emailReason = "no-email";
        }
        else
        {
            var mail = await messages.QueueAsync(db, await InputAsync(db, appointment, ContactChannel.Email, email, templateId, ct),
                MessagePurpose.Transactional, rooftops, ct);
            if (mail.Outcome == QueueOutcome.Queued)
            {
                Sent(appointment, ContactChannel.Email, mail.MessageId, now);
                return;
            }

            emailReason = Reason(mail);
        }

        LogNotSent(logger, appointment.Id, smsReason, emailReason);
    }

    private void Sent(Appointment appointment, ContactChannel channel, Guid? messageId, DateTime now)
    {
        appointment.ReminderSentAt = now;
        LogSent(logger, appointment.Id, channel, messageId);
    }

    /// <summary>The send request: the configured template when it is usable for this channel and rooftop, else the built-in text.</summary>
    private static async Task<SendMessageInput> InputAsync(
        PlatformDbContext db, Appointment appointment, ContactChannel channel, string point, Guid? templateId, CancellationToken ct)
    {
        Guid? use = null;
        if (templateId is { } id)
        {
            // The query filter hides deleted templates.
            var template = await db.Set<MessageTemplate>().AsNoTracking().Where(t => t.Id == id)
                .Select(t => new { t.Channel, t.RooftopId }).SingleOrDefaultAsync(ct);
            if (template is not null && template.Channel == channel && (template.RooftopId is null || template.RooftopId == appointment.RooftopId))
                use = id;
        }

        return new SendMessageInput(appointment.CustomerId, appointment.RooftopId, channel, point, use,
            use is null ? BuiltInText : null, use is null && channel == ContactChannel.Email ? EmailSubject : null,
            AppointmentStartUtc: appointment.ScheduledStart, CountsAsResponse: false);
    }

    /// <summary>A slug for a refusal: the consent reason or the outcome (with invalid field names, never their messages or values).</summary>
    private static string Reason(QueueResult result) => result.Outcome switch
    {
        QueueOutcome.Denied => result.Reason ?? "denied",
        QueueOutcome.NoSenderAddress => "no-sender-address",
        QueueOutcome.NotFound => "not-found",
        QueueOutcome.Invalid => "invalid (" + string.Join(", ", result.Errors?.Keys.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>()) + ")",
        QueueOutcome.Deferred => MessageService.QuietHoursReason,
        _ => result.Outcome.ToString().ToLowerInvariant(),
    };

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reminder job for appointment {AppointmentId}: nothing to send.")]
    private static partial void LogNothingToDo(ILogger logger, Guid appointmentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Appointment {AppointmentId}: reminder not due yet; rescheduled at its due time.")]
    private static partial void LogNotDue(ILogger logger, Guid appointmentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} has started; its reminder is dropped.")]
    private static partial void LogTooLate(ILogger logger, Guid appointmentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId}: reminder deferred by quiet hours to {DueAt:O}.")]
    private static partial void LogDeferred(ILogger logger, Guid appointmentId, DateTime dueAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId}: {Channel} reminder queued as message {MessageId}.")]
    private static partial void LogSent(ILogger logger, Guid appointmentId, ContactChannel channel, Guid? messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId}: no reminder sent (sms: {SmsReason}; email: {EmailReason}).")]
    private static partial void LogNotSent(ILogger logger, Guid appointmentId, string smsReason, string emailReason);
}
