using System.Data;
using DealerPlatform.Data;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Workers.Scheduling;

/// <summary>
/// Runs due <c>platform.ScheduledJob</c> rows (see <see cref="IJobScheduler"/>). Every <see cref="SchedulerOptions.PollInterval"/> (at
/// once while batches come back full) it claims up to <see cref="SchedulerOptions.BatchSize"/> jobs of every tenant with
/// <c>platform.usp_ClaimDueJobs</c>, leased for <see cref="SchedulerOptions.LeaseDuration"/>, then runs them one at a time.
/// <para>
/// Two logins. The scheduler connection string (dp_scheduler) is used ONLY to claim, complete and fail jobs: that role holds EXECUTE
/// on those three procedures and nothing else. Handler work runs on dp_app under the job's tenant, exactly like a consumer message:
/// a NEW DI scope per job, <see cref="MessageTenantContext.Set"/> with the job's tenant and a new correlation id before anything
/// resolves a context, then the scope's <see cref="PlatformDbContext"/> (dp_app, RLS applies) in one transaction holding the handler's
/// work and SaveChanges.
/// </para>
/// <para>
/// After the commit the job is completed; a crash in between leaves it leased, so it runs again once the lease expires (handlers are
/// idempotent). A handler exception rolls back and fails the attempt with backoff min(1 min × 2^(attempts-1), 1 h); the procedure
/// gives up after 10 attempts (FailedAt, Error log); a job whose 10th claim expires unsettled (its worker died every time) is given up
/// by the next claim instead of being claimed again. A job whose kind has no handler is given up at once (Error log). Completion and
/// failure name the claim (<c>Attempts</c>), so a run whose lease expired and was re-claimed, or whose job was rescheduled or cancelled
/// meanwhile, changes nothing. Logs carry TenantId, CorrelationId, JobId and Kind, and exception types only (never messages).
/// </para>
/// </summary>
public sealed partial class SchedulerHost : BackgroundService
{
    /// <summary>Upper bound of the retry backoff.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly string _connectionString;
    private readonly SchedulerOptions _options;
    private readonly ILogger<SchedulerHost> _logger;
    private readonly TimeProvider _time;

    public SchedulerHost(IServiceScopeFactory scopes, string schedulerConnectionString, SchedulerOptions options, ILogger<SchedulerHost> logger, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentException.ThrowIfNullOrWhiteSpace(schedulerConnectionString);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _scopes = scopes;
        _connectionString = schedulerConnectionString;
        _options = options;
        _logger = logger;
        _time = time;
    }

    private sealed record ClaimedJob(Guid Id, Guid TenantId, string Kind, Guid RefId, int Attempts);

    /// <summary>The wait before attempt <paramref name="attempts"/> + 1: min(1 min × 2^(attempts-1), 1 h).</summary>
    public static TimeSpan Backoff(int attempts)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 6); // 2^6 = 64 min is already past the cap
        var backoff = TimeSpan.FromMinutes(1 << exponent);
        return backoff < MaxBackoff ? backoff : MaxBackoff;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ValidateHandlers();

        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                claimed = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogBatchFailed(_logger, Describe(ex));
            }

            if (claimed < _options.BatchSize)
            {
                try { await Task.Delay(_options.PollInterval, _time, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Claims one batch and runs it; returns the number of jobs claimed (any tenant, any kind).</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var jobs = await ClaimAsync(ct);
        foreach (var job in jobs)
        {
            // Shutting down: the rest stay leased and are claimed again when their lease expires.
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProcessAsync(job, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Could not settle (complete/fail) the job: it stays leased and runs again after the lease.
                LogSettleFailed(_logger, job.Id, job.Kind, job.TenantId, Describe(ex));
            }
        }

        return jobs.Count;
    }

    private async Task ProcessAsync(ClaimedJob job, CancellationToken ct)
    {
        var correlationId = Guid.NewGuid();
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = job.TenantId, ["CorrelationId"] = correlationId, ["JobId"] = job.Id, ["JobKind"] = job.Kind,
        });

        // A fresh scope per job: tenant and DbContext never outlive it and are never shared between jobs.
        await using var scope = _scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(job.TenantId, correlationId);

        // A handler whose construction throws fails the attempt like a handler that throws.
        IScheduledJobHandler? handler;
        try
        {
            handler = scope.ServiceProvider.GetServices<IScheduledJobHandler>()
                .FirstOrDefault(h => string.Equals(h.Kind, job.Kind, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            await FailWithBackoffAsync(job, ex, ct);
            return;
        }

        if (handler is null)
        {
            LogUnknownKind(_logger, job.Kind, job.Id, job.TenantId);
            await FailAsync(job, retryAt: null, ct);
            return;
        }

        var context = new ScheduledJobContext(job.Id, job.TenantId, job.Kind, job.RefId, job.Attempts, correlationId);
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            // The run must end before its lease does, or another worker could start it too.
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            runCts.CancelAfter(_options.LeaseDuration * 0.9);
            await using var tx = await db.Database.BeginTransactionAsync(runCts.Token);
            await handler.HandleAsync(context, db, runCts.Token);
            await db.SaveChangesAsync(runCts.Token);
            await tx.CommitAsync(runCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: rolled back, still leased, runs again after the lease
        }
        catch (Exception ex)
        {
            await FailWithBackoffAsync(job, ex, ct);
            return;
        }

        if (!await CompleteAsync(job, ct))
            LogStaleClaim(_logger, job.Kind, job.Id, job.Attempts);
    }

    /// <summary>Fails the attempt with backoff (or gives up on the 10th) and logs the outcome with the exception type only.</summary>
    private async Task FailWithBackoffAsync(ClaimedJob job, Exception ex, CancellationToken ct)
    {
        var retryAt = _time.GetUtcNow().UtcDateTime + Backoff(job.Attempts);
        var outcome = await FailAsync(job, retryAt, ct);
        if (outcome == FailOutcome.GaveUp)
            LogGaveUp(_logger, job.Kind, job.Id, job.TenantId, job.Attempts, Describe(ex));
        else if (outcome == FailOutcome.Retry)
            LogRetry(_logger, job.Kind, job.Id, job.TenantId, job.Attempts, Describe(ex), retryAt);
        else
            LogStaleClaim(_logger, job.Kind, job.Id, job.Attempts);
    }

    private async Task<List<ClaimedJob>> ClaimAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("platform.usp_ClaimDueJobs", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@Batch", SqlDbType.Int) { Value = _options.BatchSize });
        cmd.Parameters.Add(new SqlParameter("@LeaseSeconds", SqlDbType.Int) { Value = (int)Math.Ceiling(_options.LeaseDuration.TotalSeconds) });

        var jobs = new List<ClaimedJob>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            jobs.Add(new ClaimedJob(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetInt32(4)));
        return jobs;
    }

    /// <summary>Completes the claim; false when it no longer matches the row (re-claimed, rescheduled or cancelled).</summary>
    private async Task<bool> CompleteAsync(ClaimedJob job, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("platform.usp_CompleteJob", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@Id", SqlDbType.UniqueIdentifier) { Value = job.Id });
        cmd.Parameters.Add(new SqlParameter("@Attempts", SqlDbType.Int) { Value = job.Attempts });
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private enum FailOutcome { Retry, GaveUp, Stale }

    /// <summary>Fails the claim: due again at <paramref name="retryAt"/>, or given up (null, or the 10th attempt).</summary>
    private async Task<FailOutcome> FailAsync(ClaimedJob job, DateTime? retryAt, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("platform.usp_FailJob", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@Id", SqlDbType.UniqueIdentifier) { Value = job.Id });
        cmd.Parameters.Add(new SqlParameter("@Attempts", SqlDbType.Int) { Value = job.Attempts });
        cmd.Parameters.Add(new SqlParameter("@RetryAt", SqlDbType.DateTime2)
        {
            Scale = 3, Value = retryAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Unspecified) : DBNull.Value,
        });
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return FailOutcome.Stale;
        return reader.IsDBNull(0) ? FailOutcome.Retry : FailOutcome.GaveUp;
    }

    /// <summary>Handler kinds must be 1-64 characters and unique: a misconfiguration stops the host at startup.</summary>
    private void ValidateHandlers()
    {
        using var scope = _scopes.CreateScope();
        var kinds = scope.ServiceProvider.GetServices<IScheduledJobHandler>().Select(h => h.Kind).ToList();
        if (kinds.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > SqlJobScheduler.MaxKindLength))
            throw new InvalidOperationException($"Scheduled job handler kinds must be 1-{SqlJobScheduler.MaxKindLength} characters.");
        var duplicate = kinds.GroupBy(k => k, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Two scheduled job handlers have kind '{duplicate.Key}'.");
    }

    /// <summary>
    /// An exception for the log without its message (handler and SQL messages can carry personal data): the types along the
    /// inner-exception chain, with each <see cref="SqlException.Number"/>.
    /// </summary>
    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 5; e = e.InnerException)
            parts.Add(e is SqlException sql ? $"{nameof(SqlException)} #{sql.Number}" : e.GetType().Name);
        return string.Join(" > ", parts);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} of tenant {TenantId} has kind {Kind}, which no handler runs; given up.")]
    private static partial void LogUnknownKind(ILogger logger, string kind, Guid jobId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) failed attempt {Attempts} ({Error}); retrying at {RetryAt:o}.")]
    private static partial void LogRetry(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts, string error, DateTime retryAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) failed attempt {Attempts} ({Error}); given up.")]
    private static partial void LogGaveUp(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled job {JobId} ({Kind}) attempt {Attempts} was re-claimed, rescheduled or cancelled while it ran; left as it is.")]
    private static partial void LogStaleClaim(ILogger logger, string kind, Guid jobId, int attempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) could not be settled ({Error}); it runs again after its lease.")]
    private static partial void LogSettleFailed(ILogger logger, Guid jobId, string kind, Guid tenantId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduler batch failed ({Error}).")]
    private static partial void LogBatchFailed(ILogger logger, string error);
}

/// <summary>DI registration of <see cref="SchedulerHost"/>.</summary>
public static class SchedulerHostServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="SchedulerHost"/> on <paramref name="schedulerConnectionString"/> (dp_scheduler) and the scoped
    /// <see cref="IJobScheduler"/>. Job scopes need what <see cref="ConsumerHostServiceCollectionExtensions.AddConsumerHost"/> registers:
    /// a scoped <see cref="MessageTenantContext"/> (as ITenantContext / ICorrelationContext) and a non-pooled
    /// <see cref="PlatformDbContext"/> on dp_app. Add handlers with <see cref="ScheduledJobHandlerServiceCollectionExtensions.AddScheduledJobHandler{THandler}"/>.
    /// </summary>
    public static IServiceCollection AddSchedulerHost(this IServiceCollection services, string schedulerConnectionString, Action<SchedulerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(schedulerConnectionString);

        var options = new SchedulerOptions();
        configure?.Invoke(options);
        options.Validate();
        services.TryAddSingleton(TimeProvider.System);
        services.AddJobScheduler();
        services.AddHostedService(sp => new SchedulerHost(
            sp.GetRequiredService<IServiceScopeFactory>(), schedulerConnectionString, options,
            sp.GetRequiredService<ILogger<SchedulerHost>>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
