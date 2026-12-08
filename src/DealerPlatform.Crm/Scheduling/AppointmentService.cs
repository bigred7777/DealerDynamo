using System.Globalization;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Scheduling;

/// <summary>How an appointment change ended (Plan 3 Task 15); the endpoints map each to its HTTP answer.</summary>
public enum AppointmentOutcome
{
    Ok,
    /// <summary>No such appointment or customer, or a rooftop outside the caller's scope (404, see <see cref="AppointmentResult.NotFoundTitle"/>).</summary>
    NotFound,
    /// <summary>A field is invalid or names an ineligible user (400, see <see cref="AppointmentResult.Errors"/>).</summary>
    Invalid,
    /// <summary>The user already has a non-cancelled appointment overlapping the slot (409 <c>overlap</c>).</summary>
    Overlap,
    /// <summary>A PATCH of a Cancelled, Showed or NoShow appointment (409 <c>invalid-status</c>).</summary>
    InvalidStatus,
    /// <summary>A status change outside the transition table (409 <c>invalid-transition</c>).</summary>
    InvalidTransition,
    /// <summary>The <c>If-Match</c> version is no longer current (412).</summary>
    Stale,
    /// <summary><c>allowOverlap</c> without <c>lead.assign</c> at the rooftop (403).</summary>
    Forbidden,
}

/// <param name="Outcome">How it ended.</param>
/// <param name="Errors">Field errors for <see cref="AppointmentOutcome.Invalid"/>.</param>
/// <param name="Id">The appointment (create).</param>
/// <param name="RowVersion">The row's new version after <see cref="AppointmentOutcome.Ok"/> (the ETag to answer with).</param>
/// <param name="NotFoundTitle">What was not found, for <see cref="AppointmentOutcome.NotFound"/>.</param>
public sealed record AppointmentResult(
    AppointmentOutcome Outcome, IReadOnlyDictionary<string, string>? Errors = null, Guid? Id = null, byte[]? RowVersion = null, string? NotFoundTitle = null)
{
    public static AppointmentResult Of(AppointmentOutcome outcome) => new(outcome);

    public static AppointmentResult NotFound(string title) => new(AppointmentOutcome.NotFound, NotFoundTitle: title);

    public static AppointmentResult Invalid(IReadOnlyDictionary<string, string> errors) => new(AppointmentOutcome.Invalid, errors);
}

/// <summary>A new appointment, shape-parsed by the endpoint (times UTC). Personal data (notes): prints the ids only.</summary>
public sealed record NewAppointment(
    Guid RooftopId, Guid CustomerId, AppointmentType Type, DateTime ScheduledStart, DateTime ScheduledEnd, Guid? UserId, string? Notes, bool AllowOverlap)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("RooftopId = ").Append(RooftopId).Append(", CustomerId = ").Append(CustomerId).Append(", UserId = ").Append(UserId);
        return true;
    }
}

/// <summary>A PATCH: each null field is left as it is (times UTC; an empty <see cref="Notes"/> clears them). Prints the ids only.</summary>
public sealed record AppointmentChanges(DateTime? ScheduledStart, DateTime? ScheduledEnd, Guid? UserId, string? Notes, bool AllowOverlap)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("UserId = ").Append(UserId);
        return true;
    }
}

/// <summary>
/// Appointments (Plan 3 Task 15). Scoped: works on the request's <see cref="PlatformDbContext"/>; callers have checked the permission
/// code and pass the rooftops the caller may act at (<c>appointment.write</c>). Writes only <c>crm.*</c>, the outbox and the scheduled
/// job; logs ids only; events carry ids only.
/// <list type="bullet">
/// <item><b>Rules.</b> The end is after the start and the length at most <see cref="MaxLength"/>; notes at most
/// <see cref="MaxNotesLength"/>. The customer must exist in the tenant (404). A user, when given, must be an active user holding
/// <c>appointment.write</c> at the rooftop, read from the tables (<see cref="LeadRouter.IsEligibleAsync(PlatformDbContext, Guid, Guid, string, CancellationToken)"/>; 400).
/// Only appointments with a user are checked for overlap: half-open <c>[start, end)</c> against that user's other non-cancelled
/// appointments at any rooftop (409 <see cref="AppointmentOutcome.Overlap"/>) unless <c>AllowOverlap</c> (the endpoint requires
/// <c>lead.assign</c> for it).</item>
/// <item><b>Concurrency.</b> Every unit runs in <see cref="LeadTransaction.RunAsync{T}"/> (1205 retry). Creates and reschedules for a user
/// first take the transaction-scoped exclusive application lock <c>crm-appt:{tenantId}:{userId}</c>, so two concurrent bookings of
/// one user's time take turns and the second sees the first. Then, in this order: the customer row, the opportunity, the appointment row
/// (all <c>UPDLOCK</c>). A refusal aborts the transaction, so nothing it wrote is kept.</item>
/// <item><b>Opportunity.</b> A <c>Sales</c> appointment moves the customer's open opportunity at the rooftop (newest,
/// <see cref="OpportunityService.FindForVisitAsync"/>) forward to <c>AppointmentSet</c>; <c>Showed</c> moves it forward to <c>Showed</c>
/// (<see cref="OpportunityService.AdvanceTo"/>: never backwards). With no open opportunity nothing is created or changed.</item>
/// <item><b>Reminder.</b> Job <see cref="CrmEvents.AppointmentReminderJob"/> at <c>ScheduledStart − </c><see cref="ReminderHoursKey"/>
/// hours (rooftop setting, then tenant; default <see cref="DefaultReminderHours"/>), stored as <c>ReminderDueAt</c>; skipped (no job,
/// <c>ReminderDueAt</c> null) when that time has passed. A reschedule moves or cancels it and clears <c>ReminderSentAt</c>; Cancelled,
/// Showed and NoShow cancel it.</item>
/// </list>
/// </summary>
public sealed partial class AppointmentService(
    PlatformDbContext db, OpportunityService opportunities, IJobScheduler jobs, ITenantSettingsCache settings, TimeProvider time,
    ILogger<AppointmentService> logger)
{
    public const string WritePermission = "appointment.write";
    public const string ReminderHoursKey = DealerPlatform.Settings.SettingKeys.AppointmentReminderHours;
    public const int DefaultReminderHours = 24;
    public const int MaxReminderHours = 720;
    public const int MaxNotesLength = 500;
    public static readonly TimeSpan MaxLength = TimeSpan.FromHours(8);

    /// <summary>The status changes allowed (anything else is <see cref="AppointmentOutcome.InvalidTransition"/>).</summary>
    public static bool IsAllowedTransition(AppointmentStatus from, AppointmentStatus to) => (from, to) switch
    {
        (AppointmentStatus.Scheduled, AppointmentStatus.Confirmed or AppointmentStatus.Cancelled or AppointmentStatus.Showed or AppointmentStatus.NoShow) => true,
        (AppointmentStatus.Confirmed, AppointmentStatus.Cancelled or AppointmentStatus.Showed or AppointmentStatus.NoShow) => true,
        _ => false,
    };

    /// <summary>Scheduled and Confirmed appointments are live: they can be edited and are reminded.</summary>
    public static bool IsLive(AppointmentStatus status) => status is AppointmentStatus.Scheduled or AppointmentStatus.Confirmed;

    /// <summary>A request time as stored: UTC (an unspecified kind is read as UTC), truncated to the millisecond (datetime2(3)).</summary>
    public static DateTime ToStoredUtc(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    /// <summary>
    /// Books an appointment (status <c>Scheduled</c>). <paramref name="overrideRooftops"/>: where the caller holds <c>lead.assign</c>, needed
    /// for <c>AllowOverlap</c> (<see cref="AppointmentOutcome.Forbidden"/> otherwise). Enqueues <c>crm.appointment.scheduled</c>.
    /// </summary>
    public async Task<AppointmentResult> CreateAsync(NewAppointment input, IReadOnlySet<Guid> overrideRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(overrideRooftops);
        if (input.AllowOverlap && !overrideRooftops.Contains(input.RooftopId))
            return AppointmentResult.Of(AppointmentOutcome.Forbidden);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Appointments need a tenant context.");
        var start = ToStoredUtc(input.ScheduledStart);
        var end = ToStoredUtc(input.ScheduledEnd);
        var notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();
        var errors = Validate(start, end, notes);
        if (errors.Count > 0)
            return AppointmentResult.Invalid(errors);
        // Outside the transaction: a settings cache miss is I/O.
        var hours = await ReminderHoursAsync(tenantId, input.RooftopId, ct);

        try
        {
            var appointment = await LeadTransaction.RunAsync(db, async token =>
            {
                if (input.UserId is { } lockUser)
                    await LockUserAsync(tenantId, lockUser, token);
                if (!await db.Set<Customer>().AnyAsync(c => c.Id == input.CustomerId, token))
                    throw new AppointmentAbort(AppointmentResult.NotFound("The customer was not found."));
                if (input.UserId is { } user)
                {
                    if (!await LeadRouter.IsEligibleAsync(db, user, input.RooftopId, WritePermission, token))
                        throw new AppointmentAbort(AppointmentResult.Invalid(UserError()));
                    if (!input.AllowOverlap && await OverlapsAsync(user, start, end, null, token))
                        throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.Overlap));
                }

                await LockCustomerAsync(input.CustomerId, token);
                if (input.Type == AppointmentType.Sales)
                    await AdvanceOpportunityAsync(input.CustomerId, input.RooftopId, OpportunityStage.AppointmentSet, token);

                var row = new Appointment
                {
                    TenantId = tenantId, RooftopId = input.RooftopId, CustomerId = input.CustomerId, Type = input.Type, ScheduledStart = start,
                    ScheduledEnd = end, UserId = input.UserId, Status = AppointmentStatus.Scheduled, Notes = notes,
                };
                db.Add(row);
                await ScheduleReminderAsync(row, hours, existing: false, token);
                db.Outbox.Enqueue(CrmEvents.AppointmentScheduled, new AppointmentEvent(row.Id, row.RooftopId, row.UserId), row.RooftopId);
                return row;
            }, ct);
            LogScheduled(logger, appointment.Id, appointment.RooftopId);
            return new AppointmentResult(AppointmentOutcome.Ok, Id: appointment.Id, RowVersion: appointment.RowVersion);
        }
        catch (AppointmentAbort abort)
        {
            return abort.Result;
        }
    }

    /// <summary>
    /// A reschedule or edit (<c>If-Match</c>): the same validation and overlap rules as a create, for the appointment as it would be.
    /// The effective user (the one named in <paramref name="changes"/>, else the current one) is checked for eligibility. Moving the start moves (or cancels) the reminder and clears
    /// <c>ReminderSentAt</c>. Cancelled, Showed and NoShow appointments are <see cref="AppointmentOutcome.InvalidStatus"/>. Enqueues
    /// <c>crm.appointment.changed</c>.
    /// </summary>
    public async Task<AppointmentResult> UpdateAsync(
        Guid id, byte[] rowVersion, AppointmentChanges changes, IReadOnlySet<Guid> allowedRooftops, IReadOnlySet<Guid> overrideRooftops,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        ArgumentNullException.ThrowIfNull(overrideRooftops);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Appointments need a tenant context.");
        var current = await db.Set<Appointment>().AsNoTracking().Where(a => a.Id == id)
            .Select(a => new { a.RooftopId, a.CustomerId, a.UserId }).SingleOrDefaultAsync(ct);
        if (current is null || !allowedRooftops.Contains(current.RooftopId))
            return AppointmentResult.NotFound("The appointment was not found.");
        if (changes.AllowOverlap && !overrideRooftops.Contains(current.RooftopId))
            return AppointmentResult.Of(AppointmentOutcome.Forbidden);
        var hours = await ReminderHoursAsync(tenantId, current.RooftopId, ct);

        try
        {
            var appointment = await LeadTransaction.RunAsync(db, async token =>
            {
                // The user whose time this books. If a concurrent change moved the appointment to someone else, its row version moved too
                // and the If-Match check below answers 412, so the lock taken here is always the right one when the change goes ahead.
                if ((changes.UserId ?? current.UserId) is { } lockUser)
                    await LockUserAsync(tenantId, lockUser, token);
                await LockCustomerAsync(current.CustomerId, token);
                var row = await LockAppointmentAsync(id, token);
                if (row is null)
                    throw new AppointmentAbort(AppointmentResult.NotFound("The appointment was not found."));
                if (!row.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.Stale));
                if (!IsLive(row.Status))
                    throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.InvalidStatus));

                var start = changes.ScheduledStart is { } s ? ToStoredUtc(s) : row.ScheduledStart;
                var end = changes.ScheduledEnd is { } e ? ToStoredUtc(e) : row.ScheduledEnd;
                var notes = changes.Notes is null ? row.Notes : string.IsNullOrWhiteSpace(changes.Notes) ? null : changes.Notes.Trim();
                var errors = Validate(start, end, notes);
                // M5: the effective assignee (the one named, else the current one) must still be eligible.
                var userId = changes.UserId ?? row.UserId;
                if (userId is { } assignee && !await LeadRouter.IsEligibleAsync(db, assignee, row.RooftopId, WritePermission, token))
                    errors["userId"] = UserError()["userId"];
                if (errors.Count > 0)
                    throw new AppointmentAbort(AppointmentResult.Invalid(errors));
                if (userId is { } user && !changes.AllowOverlap && await OverlapsAsync(user, start, end, row.Id, token))
                    throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.Overlap));

                var moved = start != row.ScheduledStart;
                row.ScheduledStart = start;
                row.ScheduledEnd = end;
                row.UserId = userId;
                row.Notes = notes;
                if (moved)
                {
                    row.ReminderSentAt = null;
                    await ScheduleReminderAsync(row, hours, existing: true, token);
                }

                db.Entry(row).Property(a => a.RowVersion).OriginalValue = rowVersion;
                db.Outbox.Enqueue(CrmEvents.AppointmentChanged, new AppointmentEvent(row.Id, row.RooftopId, row.UserId), row.RooftopId);
                return row;
            }, ct);
            LogChanged(logger, appointment.Id, "updated");
            return new AppointmentResult(AppointmentOutcome.Ok, Id: appointment.Id, RowVersion: appointment.RowVersion);
        }
        catch (AppointmentAbort abort)
        {
            return abort.Result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return AppointmentResult.Of(AppointmentOutcome.Stale);
        }
    }

    /// <summary>
    /// A status change (see <see cref="IsAllowedTransition"/>), <c>If-Match</c> (<paramref name="rowVersion"/>; 412 when stale). Cancelled, Showed and NoShow cancel the reminder; Showed moves the
    /// customer's open opportunity at the rooftop forward to <c>Showed</c>. Enqueues <c>crm.appointment.changed</c>.
    /// </summary>
    public async Task<AppointmentResult> ChangeStatusAsync(
        Guid id, byte[] rowVersion, AppointmentStatus to, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var current = await db.Set<Appointment>().AsNoTracking().Where(a => a.Id == id)
            .Select(a => new { a.RooftopId, a.CustomerId }).SingleOrDefaultAsync(ct);
        if (current is null || !allowedRooftops.Contains(current.RooftopId))
            return AppointmentResult.NotFound("The appointment was not found.");

        try
        {
            var appointment = await LeadTransaction.RunAsync(db, async token =>
            {
                await LockCustomerAsync(current.CustomerId, token);
                Opportunity? open = null;
                if (to == AppointmentStatus.Showed)
                    (_, open) = await opportunities.FindForVisitAsync(current.CustomerId, current.RooftopId, null, token);
                var row = await LockAppointmentAsync(id, token);
                if (row is null)
                    throw new AppointmentAbort(AppointmentResult.NotFound("The appointment was not found."));
                if (!row.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.Stale));
                if (!IsAllowedTransition(row.Status, to))
                    throw new AppointmentAbort(AppointmentResult.Of(AppointmentOutcome.InvalidTransition));

                row.Status = to;
                db.Entry(row).Property(a => a.RowVersion).OriginalValue = rowVersion;
                if (!IsLive(to))
                {
                    await jobs.CancelAsync(CrmEvents.AppointmentReminderJob, row.Id, token);
                    row.ReminderDueAt = null;
                }

                if (open is not null)
                    opportunities.AdvanceTo(open, OpportunityStage.Showed);
                db.Outbox.Enqueue(CrmEvents.AppointmentChanged, new AppointmentEvent(row.Id, row.RooftopId, row.UserId), row.RooftopId);
                return row;
            }, ct);
            LogChanged(logger, appointment.Id, to.ToString());
            return new AppointmentResult(AppointmentOutcome.Ok, Id: appointment.Id, RowVersion: appointment.RowVersion);
        }
        catch (AppointmentAbort abort)
        {
            return abort.Result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return AppointmentResult.Of(AppointmentOutcome.Stale);
        }
    }

    private static Dictionary<string, string> Validate(DateTime start, DateTime end, string? notes)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (end <= start)
            errors["scheduledEnd"] = "Must be after scheduledStart.";
        else if (end - start > MaxLength)
            errors["scheduledEnd"] = $"An appointment is at most {MaxLength.TotalHours:0} hours long.";
        if (notes?.Length > MaxNotesLength)
            errors["notes"] = $"At most {MaxNotesLength} characters.";
        return errors;
    }

    private static Dictionary<string, string> UserError() =>
        new(StringComparer.Ordinal) { ["userId"] = "The user must be active and hold appointment.write at the rooftop." };

    /// <summary>Serialises bookings of one user's time for the rest of the transaction (ruling 1).</summary>
    private async Task LockUserAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var resource = $"crm-appt:{tenantId}:{userId}";
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
            IF @r < 0 THROW 50121, 'Could not lock the user''s appointments.', 1;
            """, ct);
    }

    private Task LockCustomerAsync(Guid customerId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Customer WITH (UPDLOCK, ROWLOCK) WHERE Id = {customerId}", ct);

    /// <summary>The appointment row, tracked and locked (UPDLOCK, to commit); null when it does not exist or is deleted.</summary>
    private Task<Appointment?> LockAppointmentAsync(Guid id, CancellationToken ct) =>
        db.Set<Appointment>().FromSql($"SELECT * FROM crm.Appointment WITH (UPDLOCK, ROWLOCK) WHERE Id = {id}").SingleOrDefaultAsync(ct);

    /// <summary>Half-open overlap with the user's other non-cancelled appointments (any rooftop of the tenant; deleted ones excluded).</summary>
    private Task<bool> OverlapsAsync(Guid userId, DateTime start, DateTime end, Guid? except, CancellationToken ct) =>
        db.Set<Appointment>().AnyAsync(a => a.UserId == userId && a.Status != AppointmentStatus.Cancelled && a.Id != except
            && a.ScheduledStart < end && a.ScheduledEnd > start, ct);

    private async Task AdvanceOpportunityAsync(Guid customerId, Guid rooftopId, OpportunityStage stage, CancellationToken ct)
    {
        var (_, open) = await opportunities.FindForVisitAsync(customerId, rooftopId, null, ct);
        if (open is not null)
            opportunities.AdvanceTo(open, stage);
    }

    /// <summary>Schedules the reminder at <c>start − hours</c> when that is still ahead; otherwise none (cancelling any existing job).</summary>
    private async Task ScheduleReminderAsync(Appointment row, int hours, bool existing, CancellationToken ct)
    {
        var due = row.ScheduledStart.AddHours(-hours);
        if (due > time.GetUtcNow().UtcDateTime)
        {
            row.ReminderDueAt = due;
            await jobs.ScheduleAsync(CrmEvents.AppointmentReminderJob, row.Id, due, ct);
            return;
        }

        row.ReminderDueAt = null;
        if (existing)
            await jobs.CancelAsync(CrmEvents.AppointmentReminderJob, row.Id, ct);
    }

    /// <summary><see cref="ReminderHoursKey"/> for the rooftop (its row first, then the tenant's): whole hours in 1..<see cref="MaxReminderHours"/>.</summary>
    private async Task<int> ReminderHoursAsync(Guid tenantId, Guid rooftopId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(tenantId, ct)).Setting(ReminderHoursKey, rooftopId);
        if (value is null)
            return DefaultReminderHours;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) && hours is > 0 and <= MaxReminderHours)
            return hours;
        LogInvalidSetting(logger, ReminderHoursKey, tenantId, rooftopId, DefaultReminderHours);
        return DefaultReminderHours;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} scheduled at rooftop {RooftopId}.")]
    private static partial void LogScheduled(ILogger logger, Guid appointmentId, Guid rooftopId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} changed ({Change}).")]
    private static partial void LogChanged(ILogger logger, Guid appointmentId, string change);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Setting {Key} of tenant {TenantId} (rooftop {RooftopId}) is not a whole number of hours in range; using {Default}.")]
    private static partial void LogInvalidSetting(ILogger logger, string key, Guid tenantId, Guid rooftopId, int @default);

    /// <summary>Ends an appointment transaction without committing: <see cref="LeadTransaction.RunAsync{T}"/> rolls back and rethrows.</summary>
    private sealed class AppointmentAbort(AppointmentResult result) : Exception("Appointment change refused: " + result.Outcome)
    {
        public AppointmentResult Result { get; } = result;
    }
}
