using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Processes;

/// <summary>One step of a create or update request, shape-parsed by the endpoint (<c>stepType</c> still text).</summary>
public sealed record SalesProcessStepInput(int? Sequence, string? StepType, int? OffsetMinutes, string? Title, Guid? MessageTemplateId, bool? AutoSend);

/// <summary>A create or update request: the process fields and its whole step list (an update replaces the steps).</summary>
public sealed record SalesProcessInput(
    string? Name, string? Description, string? AppliesToSourceCategory, bool? IsActive, IReadOnlyList<SalesProcessStepInput>? Steps);

/// <summary>
/// Sales-process configuration (Plan 3 Task 13; <c>/api/crm/sales-processes</c>, <c>crm.configure</c>). Scoped: the request's context.
/// <list type="bullet">
/// <item><b>Rules.</b> <c>name</c> 1-200 characters; <c>description</c> ≤ 500; <c>appliesToSourceCategory</c> a
/// <see cref="LeadSourceCategory"/> or null (the fallback process); at most <see cref="MaxSteps"/> steps, each with a <c>sequence</c>
/// (≥ 0, unique in the request), a <c>stepType</c> (<see cref="TaskType"/>), <c>offsetMinutes</c> 0..<see cref="MaxOffsetMinutes"/>
/// (counted from enrollment), a <c>title</c> ≤ 200. A <c>messageTemplateId</c> is only for Email and Sms steps and must name a
/// template of that channel; <c>autoSend</c> needs an Email or Sms step and such a template. Errors are keyed <c>steps[i].field</c>.</item>
/// <item><b>Update</b> replaces the step list: a step whose sequence is kept is updated in place (same id, so tasks and enrollments
/// that name it stay linked); a sequence no longer listed is soft-deleted; a new sequence is inserted. The process row is always
/// written, so its row version (the ETag) changes with any step change.</item>
/// <item><b>Delete</b> soft-deletes the process and its steps and stops its Active and Paused enrollments (reason
/// <see cref="DeletedReason"/>; open process tasks are cancelled, step jobs cancelled), in one transaction with deadlock retry
/// (<see cref="LeadTransaction"/>).</item>
/// </list>
/// Deactivating (<c>isActive: false</c>) only stops new enrollments; running ones continue. An active process with an automatic email
/// step needs unsubscribe links and a postal address for every rooftop (<c>AutoEmailErrorsAsync</c>, final review I3).
/// </summary>
public sealed class SalesProcessService(PlatformDbContext db, EnrollmentService enrollments, ITenantSettingsCache settings, UnsubscribeTokens tokens)
{
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 500;
    public const int MaxTitleLength = 200;
    public const int MaxSteps = 50;
    public const int MaxOffsetMinutes = 366 * 24 * 60;
    public const string DeletedReason = "process-deleted";

    public async Task<PipelineResult> CreateAsync(SalesProcessInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var parsed = await ValidateAsync(input, errors, ct);
        if (parsed is null)
            return new PipelineResult(PipelineOutcome.Invalid, errors);

        var process = new SalesProcess { TenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Sales process writes need a tenant context.") };
        Apply(process, parsed);
        db.Add(process);
        foreach (var step in parsed.Steps)
            db.Add(NewStep(process, step));
        await db.SaveChangesAsync(ct);
        return new PipelineResult(PipelineOutcome.Ok, RowVersion: process.RowVersion, Id: process.Id);
    }

    public async Task<PipelineResult> UpdateAsync(Guid id, byte[] rowVersion, SalesProcessInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var process = await db.Set<SalesProcess>().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (process is null)
            return PipelineResult.Of(PipelineOutcome.NotFound);
        if (!process.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return PipelineResult.Of(PipelineOutcome.Stale);

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var parsed = await ValidateAsync(input, errors, ct);
        if (parsed is null)
            return new PipelineResult(PipelineOutcome.Invalid, errors);

        Apply(process, parsed);
        // Always an UPDATE of the process row (with the If-Match check), so a steps-only change also moves the ETag.
        db.Entry(process).State = EntityState.Modified;
        db.Entry(process).Property(p => p.RowVersion).OriginalValue = rowVersion;

        var existing = await db.Set<SalesProcessStep>().Where(s => s.SalesProcessId == id).ToListAsync(ct);
        var bySequence = parsed.Steps.ToDictionary(s => s.Sequence);
        foreach (var step in existing)
        {
            if (bySequence.Remove(step.Sequence, out var replacement))
                ApplyStep(step, replacement);
            else
                db.Remove(step); // soft delete
        }

        foreach (var step in bySequence.Values)
            db.Add(NewStep(process, step));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }

        return new PipelineResult(PipelineOutcome.Ok, RowVersion: process.RowVersion);
    }

    public async Task<PipelineResult> DeleteAsync(Guid id, byte[] rowVersion, CancellationToken ct)
    {
        try
        {
            // One transaction with deadlock retry (R40): joins a caller's transaction, or owns one (LeadTransaction).
            return await LeadTransaction.RunAsync(db, token => DeleteInTransactionAsync(id, rowVersion, token), ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }

    private async Task<PipelineResult> DeleteInTransactionAsync(Guid id, byte[] rowVersion, CancellationToken ct)
    {
        // Reloaded on every attempt: a deadlock retry clears the change tracker.
        var process = await db.Set<SalesProcess>().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (process is null)
            return PipelineResult.Of(PipelineOutcome.NotFound);
        if (!process.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return PipelineResult.Of(PipelineOutcome.Stale);

        var leads = await db.Set<ProcessEnrollment>()
            .Where(e => e.SalesProcessId == id && (e.Status == EnrollmentStatus.Active || e.Status == EnrollmentStatus.Paused) && e.LeadId != null)
            .Select(e => e.LeadId!.Value).Distinct().OrderBy(l => l).ToListAsync(ct);
        foreach (var leadId in leads)
            await enrollments.StopAsync(db, leadId, DeletedReason, autoOnly: false, ct);
        // An enrollment without a lead (opportunity-only; none are created yet) only needs its job cancelled.
        var orphans = await db.Set<ProcessEnrollment>()
            .Where(e => e.SalesProcessId == id && (e.Status == EnrollmentStatus.Active || e.Status == EnrollmentStatus.Paused) && e.LeadId == null)
            .ToListAsync(ct);
        foreach (var orphan in orphans)
        {
            orphan.Status = EnrollmentStatus.Stopped;
            orphan.StopReason = DeletedReason;
            orphan.CurrentStepId = null;
            orphan.CurrentStepDueAt = null;
            await new SqlJobScheduler(db).CancelAsync(CrmEvents.ProcessStepJob, orphan.Id, ct);
        }

        foreach (var step in await db.Set<SalesProcessStep>().Where(s => s.SalesProcessId == id).ToListAsync(ct))
            db.Remove(step);
        db.Entry(process).Property(p => p.RowVersion).OriginalValue = rowVersion;
        db.Remove(process);
        await db.SaveChangesAsync(ct);
        return PipelineResult.Of(PipelineOutcome.Ok);
    }

    private sealed record ParsedStep(int Sequence, TaskType StepType, int OffsetMinutes, string? Title, Guid? MessageTemplateId, bool AutoSend);

    private sealed record Parsed(string Name, string? Description, LeadSourceCategory? Category, bool IsActive, List<ParsedStep> Steps);

    private async Task<Parsed?> ValidateAsync(SalesProcessInput input, Dictionary<string, string> errors, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name))
            errors["name"] = "Required.";
        else if (name.Length > MaxNameLength)
            errors["name"] = $"At most {MaxNameLength} characters.";
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (description?.Length > MaxDescriptionLength)
            errors["description"] = $"At most {MaxDescriptionLength} characters.";
        LeadSourceCategory? category = null;
        if (input.AppliesToSourceCategory is not null && (category = ParseEnum<LeadSourceCategory>(input.AppliesToSourceCategory)) is null)
            errors["appliesToSourceCategory"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadSourceCategory>())}, or null.";

        var inputs = input.Steps ?? [];
        if (inputs.Count > MaxSteps)
            errors["steps"] = $"At most {MaxSteps} steps.";
        var templateIds = inputs.Select(s => s?.MessageTemplateId).OfType<Guid>().Distinct().ToList();
        var templates = templateIds.Count == 0
            ? new Dictionary<Guid, ContactChannel>()
            : await db.Set<MessageTemplate>().AsNoTracking().Where(t => templateIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Channel, ct);

        var steps = new List<ParsedStep>();
        var sequences = new HashSet<int>();
        for (var i = 0; i < inputs.Count; i++)
        {
            var s = inputs[i];
            var key = $"steps[{i}]";
            if (s is null)
            {
                errors[key] = "Required.";
                continue;
            }

            var before = errors.Count;
            if (s.Sequence is not { } sequence)
                errors[key + ".sequence"] = "Required.";
            else if (sequence < 0)
                errors[key + ".sequence"] = "Must be 0 or more.";
            else if (!sequences.Add(sequence))
                errors[key + ".sequence"] = "Two steps have this sequence.";
            var type = ParseEnum<TaskType>(s.StepType);
            if (type is null)
                errors[key + ".stepType"] = $"Must be one of {string.Join(", ", Enum.GetNames<TaskType>())}.";
            if (s.OffsetMinutes is not { } offset)
                errors[key + ".offsetMinutes"] = "Required.";
            else if (offset is < 0 or > MaxOffsetMinutes)
                errors[key + ".offsetMinutes"] = $"Must be between 0 and {MaxOffsetMinutes}.";
            var title = string.IsNullOrWhiteSpace(s.Title) ? null : s.Title.Trim();
            if (title?.Length > MaxTitleLength)
                errors[key + ".title"] = $"At most {MaxTitleLength} characters.";

            var messaging = type is TaskType.Email or TaskType.Sms;
            var autoSend = s.AutoSend ?? false;
            if (autoSend && type is not null && !messaging)
                errors[key + ".autoSend"] = "Only Email and Sms steps can be sent automatically.";
            if (s.MessageTemplateId is { } templateId)
            {
                if (type is not null && !messaging)
                    errors.TryAdd(key + ".messageTemplateId", "Only Email and Sms steps take a template.");
                else if (!templates.TryGetValue(templateId, out var channel))
                    errors[key + ".messageTemplateId"] = "No such template.";
                else if (type is { } t && channel.ToString() != t.ToString())
                    errors[key + ".messageTemplateId"] = $"The template is for {channel}; this step is {t}.";
            }
            else if (autoSend && messaging)
            {
                errors[key + ".messageTemplateId"] = $"An automatic {type} step needs a {type} template.";
            }

            if (errors.Count == before)
                steps.Add(new ParsedStep(s.Sequence!.Value, type!.Value, s.OffsetMinutes!.Value, title, s.MessageTemplateId, autoSend));
        }

        var isActive = input.IsActive ?? true;
        if (errors.Count == 0 && isActive && steps.Any(s => s.AutoSend && s.StepType == TaskType.Email))
            await AutoEmailErrorsAsync(errors, ct);
        return errors.Count > 0 ? null : new Parsed(name!, description, category, isActive, steps);
    }

    /// <summary>
    /// Final review I3, for an active process with an automatic email step (saving or enabling it): automated email carries the CAN-SPAM
    /// footer (<see cref="EmailFooter"/>), so this host must be able to issue unsubscribe links and every rooftop (a process is tenant-wide,
    /// so any rooftop's leads may enroll) must have an effective <see cref="EmailFooter.PostalAddressKey"/>, as campaign scheduling checks.
    /// A step that still cannot carry it at send time is skipped with a note. Messages name settings and rooftops, never values.
    /// </summary>
    private async Task AutoEmailErrorsAsync(Dictionary<string, string> errors, CancellationToken ct)
    {
        if (!tokens.CanIssueLinks)
            errors["unsubscribe"] =
                $"Automatic email steps need unsubscribe links, and '{UnsubscribeOptions.SigningKeyKey}' (or '{UnsubscribeOptions.PublicBaseUrlKey}') is not configured on this server.";
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Sales process writes need a tenant context.");
        var snapshot = await settings.GetAsync(tenantId, ct);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name }).ToListAsync(ct);
        var missing = rooftops.Where(r => string.IsNullOrWhiteSpace(snapshot.Setting(EmailFooter.PostalAddressKey, r.Id))).Select(r => r.Name).ToList();
        if (missing.Count > 0)
            errors["postalAddress"] =
                $"Automatic email steps need a postal address (setting '{EmailFooter.PostalAddressKey}' on the rooftop or the tenant); missing for: {string.Join(", ", missing)}.";
    }

    private static void Apply(SalesProcess process, Parsed parsed)
    {
        process.Name = parsed.Name;
        process.Description = parsed.Description;
        process.AppliesToSourceCategory = parsed.Category;
        process.IsActive = parsed.IsActive;
    }

    private static SalesProcessStep NewStep(SalesProcess process, ParsedStep step)
    {
        var row = new SalesProcessStep { TenantId = process.TenantId, SalesProcessId = process.Id };
        ApplyStep(row, step);
        return row;
    }

    private static void ApplyStep(SalesProcessStep row, ParsedStep step)
    {
        row.Sequence = step.Sequence;
        row.StepType = step.StepType;
        row.OffsetMinutes = step.OffsetMinutes;
        row.Title = step.Title;
        row.MessageTemplateId = step.MessageTemplateId;
        row.AutoSend = step.AutoSend;
    }

    private static T? ParseEnum<T>(string? value) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && char.IsLetter(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;
}
