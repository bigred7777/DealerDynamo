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
/// <c>platform.usp_ClaimDueJobs</c>, all leased for <see cref="SchedulerOptions.LeaseDuration"/>, then runs them one at a time.
/// <para>
/// Two logins. The scheduler connection string (dp_scheduler) is used ONLY to claim, complete, fail and release jobs: that role holds
/// EXECUTE on those four procedures and nothing else. Handler work runs on dp_app under the job's tenant, exactly like a consumer
/// message: a NEW DI scope per job, <see cref="MessageTenantContext.Set"/> with the job's tenant and a new correlation id before
/// anything resolves a context, then the scope's <see cref="PlatformDbContext"/> (dp_app, RLS applies) in one transaction holding the
/// handler's work and SaveChanges.
/// </para>
/// <para>
/// Lease budget. The whole batch shares one lease, so each job may only use what is left of it when it starts. The host keeps the
/// lease end on its own clock (<see cref="TimeProvider"/> read just before the claim, plus the lease: never later than the database's
/// lease end). Before each job it computes remaining = lease end - now - <see cref="SchedulerOptions.LeaseMargin"/>. If that is at most
/// <see cref="SchedulerOptions.MinimumRunTime"/> the job is not started but released (<c>usp_ReleaseJob</c>: lease cleared, the claim's
/// attempt not counted), so any worker can claim it at once with a full lease. Otherwise the run is cancelled after remaining, which
/// fails the attempt (backoff) before another worker could re-claim it. A job therefore never runs on two workers at once unless the
/// host's and the database's clocks drift apart by more than the margin.
/// </para>
/// <para>
/// After the commit the job is completed; a crash in between leaves it leased, so it runs again once the lease expires (handlers are
/// idempotent). A transient handler failure (<see cref="ConsumerHost.IsTransient"/>: a 1205 deadlock victim, a dropped connection, a
/// timeout) rolls back and releases the job (<c>usp_ReleaseJob</c>: the attempt is not counted, it is due again at once) while it has been due
/// for at most <see cref="SchedulerOptions.MaxTransientAge"/> (database clock); after that it is counted like any other failure. Any other handler
/// exception rolls back and fails the attempt with backoff min(1 min × 2^(attempts-1), 1 h), Warning log; the
/// 10th failed attempt gives it up (FailedAt, Error log). A job whose kind no registered handler runs is treated the same way (ruling
/// R10: an older worker in a rolling deploy must not kill jobs of a new kind): Warning "no handler for kind" on each retry, Error at
/// give-up. A job whose 10th claim expires unsettled (its worker died every time) is given up by the next claim instead of being
/// claimed again. Complete, fail and release present the claim token (Attempts, LeaseUntil; ruling R12), so a run whose lease
/// expired and was re-claimed, or whose job was rescheduled or cancelled meanwhile, changes nothing. Logs carry TenantId,
/// CorrelationId, JobId and Kind, and exception types only (never messages).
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

    /// <summary>A claimed job; (<see cref="Attempts"/>, <see cref="LeaseUntil"/>) is its claim token (database time).</summary>
    private sealed record ClaimedJob(Guid Id, Guid TenantId, string Kind, Guid RefId, int Attempts, DateTime LeaseUntil, DateTime DueAt)
    {
        /// <summary>When the claim was made, on the database clock: the procedure sets LeaseUntil = now + the lease seconds it was given.</summary>
        public DateTime ClaimedAt(int leaseSeconds) => LeaseUntil.AddSeconds(-leaseSeconds);
    }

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
            catch (Exception ex) when (stoppingToken.IsCancellationRequested)
            {
                // Plan 4 Task 15: stopping. A cancelled claim surfaces as a SqlException or a closed connection, not a cancellation: a clean
                // stop (claimed jobs stay leased and run again after their lease), never an error.
                LogStoppingBatchEnded(_logger, Describe(ex));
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
        // Read before the claim, so this lease end is never later than the one the database stores.
        var leaseEnd = _time.GetUtcNow() + _options.LeaseDuration;
        var jobs = await ClaimAsync(ct);
        foreach (var job in jobs)
        {
            // Shutting down: the rest stay leased and are claimed again when their lease expires.
            ct.ThrowIfCancellationRequested();
            try
            {
                var remaining = leaseEnd - _time.GetUtcNow() - _options.LeaseMargin;
                if (remaining <= _options.MinimumRunTime)
                {
                    var released = await ReleaseAsync(job, ct);
                    LogReleased(_logger, job.Kind, job.Id, job.TenantId, released);
                    continue;
                }

                await ProcessAsync(job, remaining, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                // Plan 4 Task 15: stopping while the job settled (a cancelled command surfaces as a SqlException): it stays leased and runs
                // again after the lease. A clean stop; the rest of the batch is left as well.
                LogStoppingSettle(_logger, job.Id, job.Kind, job.TenantId, Describe(ex));
                throw new OperationCanceledException("The scheduler is stopping.", ex, ct);
            }
            catch (Exception ex)
            {
                // Could not settle (complete/fail/release) the job: it stays leased and runs again after the lease.
                LogSettleFailed(_logger, job.Id, job.Kind, job.TenantId, Describe(ex));
            }
        }

        return jobs.Count;
    }

    private async Task ProcessAsync(ClaimedJob job, TimeSpan runBudget, CancellationToken ct)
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
            await FailWithBackoffAsync(job, Describe(ex), ct);
            return;
        }

        if (handler is null)
        {
            await FailWithBackoffAsync(job, error: null, ct);
            return;
        }

        var context = new ScheduledJobContext(job.Id, job.TenantId, job.Kind, job.RefId, job.Attempts, correlationId);
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            // The run must end before what is left of the batch's lease does, or another worker could start it too.
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            runCts.CancelAfter(runBudget);
            await using var tx = await db.Database.BeginTransactionAsync(runCts.Token);
            await handler.HandleAsync(context, db, runCts.Token);
            await db.SaveChangesAsync(runCts.Token);
            await tx.CommitAsync(runCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: rolled back, still leased, runs again after the lease
        }
        catch (Exception ex) when (ConsumerHost.IsTransient(ex) && WithinTransientAge(job))
        {
            // Task 16 fix round 1 (I2): a transient failure (1205 deadlock victim, dropped connection, timeout; ConsumerHost's
            // classifier) rolled back and is not the job's fault. Released like a job left too little lease: the claim's attempt is not
            // counted toward the give-up and the job is due again at once. Fix round 2: only within MaxTransientAge of its DueAt; after
            // that it falls through to the counted failure below (backoff moves DueAt, starting a new window; the 10th gives up).
            var released = await ReleaseAsync(job, ct);
            LogTransientReleased(_logger, job.Kind, job.Id, job.TenantId, Describe(ex), released);
            return;
        }
        catch (Exception ex)
        {
            await FailWithBackoffAsync(job, Describe(ex), ct);
            return;
        }

        if (!await CompleteAsync(job, ct))
            LogStaleClaim(_logger, job.Kind, job.Id, job.Attempts);
    }

    /// <summary>
    /// Fails the attempt with backoff (the 10th gives it up) and logs the outcome: <paramref name="error"/> is the exception type chain,
    /// or null when no handler runs the job's kind.
    /// </summary>
    private async Task FailWithBackoffAsync(ClaimedJob job, string? error, CancellationToken ct)
    {
        var retryAt = _time.GetUtcNow().UtcDateTime + Backoff(job.Attempts);
        var outcome = await FailAsync(job, retryAt, ct);
        switch (outcome, error)
        {
            case (FailOutcome.Retry, null): LogNoHandlerRetry(_logger, job.Kind, job.Id, job.TenantId, job.Attempts, retryAt); break;
            case (FailOutcome.GaveUp, null): LogNoHandlerGaveUp(_logger, job.Kind, job.Id, job.TenantId, job.Attempts); break;
            case (FailOutcome.Retry, { } e): LogRetry(_logger, job.Kind, job.Id, job.TenantId, job.Attempts, e, retryAt); break;
            case (FailOutcome.GaveUp, { } e): LogGaveUp(_logger, job.Kind, job.Id, job.TenantId, job.Attempts, e); break;
            default: LogStaleClaim(_logger, job.Kind, job.Id, job.Attempts); break;
        }
    }

    private async Task<List<ClaimedJob>> ClaimAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("platform.usp_ClaimDueJobs", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@Batch", SqlDbType.Int) { Value = _options.BatchSize });
        cmd.Parameters.Add(new SqlParameter("@LeaseSeconds", SqlDbType.Int) { Value = LeaseSeconds });

        var jobs = new List<ClaimedJob>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            jobs.Add(new ClaimedJob(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetInt32(4), reader.GetDateTime(5), reader.GetDateTime(6)));
        return jobs;
    }

    private SqlCommand TokenCommand(SqlConnection conn, string procedure, ClaimedJob job)
    {
        var cmd = new SqlCommand(procedure, conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@Id", SqlDbType.UniqueIdentifier) { Value = job.Id });
        cmd.Parameters.Add(new SqlParameter("@Attempts", SqlDbType.Int) { Value = job.Attempts });
        cmd.Parameters.Add(new SqlParameter("@LeaseUntil", SqlDbType.DateTime2) { Scale = 3, Value = job.LeaseUntil });
        return cmd;
    }

    /// <summary>Completes the claim; false when its token no longer matches the row (re-claimed, rescheduled or cancelled).</summary>
    private async Task<bool> CompleteAsync(ClaimedJob job, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = TokenCommand(conn, "platform.usp_CompleteJob", job);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>Gives the claim back unrun, without counting its attempt; false when its token no longer matches.</summary>
    private async Task<bool> ReleaseAsync(ClaimedJob job, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = TokenCommand(conn, "platform.usp_ReleaseJob", job);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private int LeaseSeconds => (int)Math.Ceiling(_options.LeaseDuration.TotalSeconds);

    /// <summary>
    /// Whether a transient failure may still be released uncounted: the job has been due (DueAt; a release leaves it unchanged) for at
    /// most <see cref="SchedulerOptions.MaxTransientAge"/> at the claim. Both instants are on the database clock, the clock the claim
    /// compares DueAt with.
    /// </summary>
    private bool WithinTransientAge(ClaimedJob job) => job.ClaimedAt(LeaseSeconds) - job.DueAt <= _options.MaxTransientAge;

    private enum FailOutcome { Retry, GaveUp, Stale }

    /// <summary>Fails the claim: due again at <paramref name="retryAt"/>, or given up on its 10th attempt.</summary>
    private async Task<FailOutcome> FailAsync(ClaimedJob job, DateTime retryAt, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = TokenCommand(conn, "platform.usp_FailJob", job);
        cmd.Parameters.Add(new SqlParameter("@RetryAt", SqlDbType.DateTime2) { Scale = 3, Value = DateTime.SpecifyKind(retryAt, DateTimeKind.Unspecified) });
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled job {JobId} (tenant {TenantId}): no handler for kind {Kind} on attempt {Attempts}; retrying at {RetryAt:o}.")]
    private static partial void LogNoHandlerRetry(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts, DateTime retryAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} (tenant {TenantId}): no handler for kind {Kind} after {Attempts} attempts; given up.")]
    private static partial void LogNoHandlerGaveUp(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) failed attempt {Attempts} ({Error}); retrying at {RetryAt:o}.")]
    private static partial void LogRetry(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts, string error, DateTime retryAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) failed attempt {Attempts} ({Error}); given up.")]
    private static partial void LogGaveUp(ILogger logger, string kind, Guid jobId, Guid tenantId, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) not started: too little of its batch's lease left; released for another claim ({Released}).")]
    private static partial void LogReleased(ILogger logger, string kind, Guid jobId, Guid tenantId, bool released);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) hit a transient failure ({Error}); released without counting the attempt ({Released}).")]
    private static partial void LogTransientReleased(ILogger logger, string kind, Guid jobId, Guid tenantId, string error, bool released);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled job {JobId} ({Kind}) attempt {Attempts} was re-claimed, rescheduled or cancelled while it ran; left as it is.")]
    private static partial void LogStaleClaim(ILogger logger, string kind, Guid jobId, int attempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobId} ({Kind}, tenant {TenantId}) could not be settled ({Error}); it runs again after its lease.")]
    private static partial void LogSettleFailed(ILogger logger, Guid jobId, string kind, Guid tenantId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduler batch failed ({Error}).")]
    private static partial void LogBatchFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduler stopping: the batch in progress ended with {Error}; claimed jobs run again after their lease.")]
    private static partial void LogStoppingBatchEnded(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduler stopping: job {JobId} ({Kind}, tenant {TenantId}) ended with {Error}; it runs again after its lease.")]
    private static partial void LogStoppingSettle(ILogger logger, Guid jobId, string kind, Guid tenantId, string error);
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
