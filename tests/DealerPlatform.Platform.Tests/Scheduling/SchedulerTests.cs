using System.Collections.Concurrent;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers;
using DealerPlatform.Workers.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Scheduling;

/// <summary>
/// The tenant-aware job scheduler (Plan 3 Task 2): platform.ScheduledJob, its procedures, <see cref="IJobScheduler"/> (dp_app, inside
/// the business transaction) and <see cref="SchedulerHost"/> (claims as dp_scheduler, runs handlers as dp_app under the job's tenant).
/// SQL time cannot be shifted, so due jobs are scheduled in the past and future ones an hour ahead; a retry's due time is moved back
/// with the admin login to drive the next attempt.
/// </summary>
[Collection("platform")]
public sealed class SchedulerTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private SqlServerFixture Sql => platform.Sql;

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static string NewKind(string what) => $"test.{what}.{Unique()}";

    private static DateTime Past => DateTime.UtcNow.AddMinutes(-5);

    private sealed record Run(ScheduledJobContext Job, Guid SessionTenant, string Login, List<Guid> VisibleRooftopTenants, Guid? ContextTenant);

    private sealed class RecordingHandler(string kind, Func<ScheduledJobContext, PlatformDbContext, CancellationToken, Task>? body = null)
        : IScheduledJobHandler
    {
        public string Kind => kind;

        public ConcurrentQueue<Run> Runs { get; } = new();

        public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
        {
            var session = await db.Database.SqlQueryRaw<Guid>("SELECT TRY_CONVERT(uniqueidentifier, SESSION_CONTEXT(N'TenantId')) AS Value").SingleAsync(ct);
            var login = await db.Database.SqlQueryRaw<string>("SELECT SUSER_SNAME() AS Value").SingleAsync(ct);
            var rooftops = await db.Set<Rooftop>().Select(r => r.TenantId).Distinct().ToListAsync(ct);
            Runs.Enqueue(new Run(job, session, login, rooftops, db.Tenant.TenantId));
            if (body is not null)
                await body(job, db, ct);
        }
    }

    private sealed class ListLogger : ILogger<SchedulerHost>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private sealed class Scheduler(SchedulerHost host, ServiceProvider services, ListLogger logger) : IAsyncDisposable
    {
        public SchedulerHost Host => host;
        public ListLogger Logger => logger;

        /// <summary>Runs claim batches until one claims nothing (other tests' leftovers included).</summary>
        public async Task DrainAsync()
        {
            for (var i = 0; i < 100 && await host.RunOnceAsync(Ct) > 0; i++) { }
        }

        public async ValueTask DisposeAsync()
        {
            host.Dispose();
            await services.DisposeAsync();
        }
    }

    private Scheduler NewScheduler(IEnumerable<IScheduledJobHandler> handlers, TimeProvider? time = null, int batchSize = 50, Action<SchedulerOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<MessageTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(Sql.AppConnectionString));
        services.AddJobScheduler();
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var logger = new ListLogger();
        var host = new SchedulerHost(
            provider.GetRequiredService<IServiceScopeFactory>(), Sql.SchedulerConnectionString,
            Options(batchSize, configure), logger, time ?? TimeProvider.System);
        return new Scheduler(host, provider, logger);
    }

    private Scheduler NewScheduler(params IScheduledJobHandler[] handlers) => NewScheduler(handlers, null);

    private static SchedulerOptions Options(int batchSize, Action<SchedulerOptions>? configure)
    {
        var options = new SchedulerOptions { BatchSize = batchSize };
        configure?.Invoke(options);
        return options;
    }

    private async Task ScheduleAsync(Guid tenant, string kind, Guid refId, DateTime dueAtUtc)
    {
        await using var db = TenantScope.Create(Sql, tenant);
        await new SqlJobScheduler(db).ScheduleAsync(kind, refId, dueAtUtc, Ct);
    }

    private async Task CancelAsync(Guid tenant, string kind, Guid refId)
    {
        await using var db = TenantScope.Create(Sql, tenant);
        await new SqlJobScheduler(db).CancelAsync(kind, refId, Ct);
    }

    private sealed record JobRow(Guid Id, int Attempts, DateTime DueAt, DateTime? LeaseUntil, DateTime? CompletedAt, DateTime? FailedAt);

    private async Task<List<JobRow>> RowsAsync(Guid tenant, string kind, Guid refId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString, """
            SELECT Id, Attempts, DueAt, LeaseUntil, CompletedAt, FailedAt FROM platform.ScheduledJob
            WHERE TenantId = @t AND Kind = @k AND RefId = @r
            """, ("@t", tenant), ("@k", kind), ("@r", refId)))
        .Select(r => new JobRow((Guid)r[0]!, (int)r[1]!, (DateTime)r[2]!, (DateTime?)r[3], (DateTime?)r[4], (DateTime?)r[5]))
        .ToList();

    private async Task<JobRow> RowAsync(Guid tenant, string kind, Guid refId) => Assert.Single(await RowsAsync(tenant, kind, refId));

    private Task MakeDueAsync(Guid id) => Db.ExecAsync(Sql.AdminConnectionString,
        "UPDATE platform.ScheduledJob SET DueAt = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE Id = @i", ("@i", id));

    /// <summary>A claim: the job and its token (Attempts, LeaseUntil), as usp_ClaimDueJobs returns it.</summary>
    private static async Task<List<(Guid Id, Guid TenantId, string Kind, Guid RefId, int Attempts, DateTime LeaseUntil)>> ClaimAsync(SqlConnection conn, int batch, int leaseSeconds)
    {
        var rows = await Db.QueryAsync(conn, "EXEC platform.usp_ClaimDueJobs @Batch = @b, @LeaseSeconds = @l", ("@b", batch), ("@l", leaseSeconds));
        return rows.Select(r => ((Guid)r[0]!, (Guid)r[1]!, (string)r[2]!, (Guid)r[3]!, (int)r[4]!, (DateTime)r[5]!)).ToList();
    }

    /// <summary>Calls a token procedure with the lease end typed datetime2(3), as the host does (AddWithValue would send datetime and round it).</summary>
    private static async Task<int> TokenExecAsync(SqlConnection conn, string sql, Guid id, int attempts, DateTime leaseUntil, DateTime? retryAt = null)
    {
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add(new SqlParameter("@i", System.Data.SqlDbType.UniqueIdentifier) { Value = id });
        cmd.Parameters.Add(new SqlParameter("@a", System.Data.SqlDbType.Int) { Value = attempts });
        cmd.Parameters.Add(new SqlParameter("@l", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = leaseUntil });
        if (retryAt is { } r)
            cmd.Parameters.Add(new SqlParameter("@r", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = r });
        return await cmd.ExecuteNonQueryAsync();
    }

    private static Task<int> CompleteAsync(SqlConnection conn, Guid id, int attempts, DateTime leaseUntil) =>
        TokenExecAsync(conn, "EXEC platform.usp_CompleteJob @Id = @i, @Attempts = @a, @LeaseUntil = @l", id, attempts, leaseUntil);

    private static Task<int> FailAsync(SqlConnection conn, Guid id, int attempts, DateTime leaseUntil, DateTime retryAt) =>
        TokenExecAsync(conn, "EXEC platform.usp_FailJob @Id = @i, @Attempts = @a, @LeaseUntil = @l, @RetryAt = @r", id, attempts, leaseUntil, retryAt);

    [Fact]
    public async Task Scheduled_job_runs_once_in_its_tenant()
    {
        var (a, _) = await TestData.SeedTenantAsync(Sql, "Sched A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(Sql, "Sched B " + Unique());
        var kind = NewKind("run");
        var refId = Guid.NewGuid();
        await ScheduleAsync(a, kind, refId, Past);

        var handler = new RecordingHandler(kind);
        await using var scheduler = NewScheduler(handler);
        await scheduler.DrainAsync();
        await scheduler.DrainAsync();

        var run = Assert.Single(handler.Runs);
        Assert.Equal(a, run.Job.TenantId);
        Assert.Equal(kind, run.Job.Kind);
        Assert.Equal(refId, run.Job.RefId);
        Assert.Equal(1, run.Job.Attempts);
        Assert.NotEqual(Guid.Empty, run.Job.CorrelationId);
        // The handler runs as dp_app (RLS applies) with the job's tenant in SESSION_CONTEXT and in the scope's tenant context.
        Assert.Equal(a, run.SessionTenant);
        Assert.Equal(a, run.ContextTenant);
        Assert.Equal("dp_app_test", run.Login);
        Assert.Equal([a], run.VisibleRooftopTenants);
        Assert.DoesNotContain(b, run.VisibleRooftopTenants);

        var row = await RowAsync(a, kind, refId);
        Assert.NotNull(row.CompletedAt);
        Assert.Null(row.FailedAt);
        Assert.Null(row.LeaseUntil);
    }

    [Fact]
    public async Task Reschedule_replaces_due_time()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Resched " + Unique());
        var kind = NewKind("resched");
        var refId = Guid.NewGuid();
        var later = DateTime.UtcNow.AddHours(1);
        await ScheduleAsync(t, kind, refId, later);

        var handler = new RecordingHandler(kind);
        await using var scheduler = NewScheduler(handler);
        await scheduler.DrainAsync();
        Assert.Empty(handler.Runs);
        var future = await RowAsync(t, kind, refId);
        Assert.InRange(future.DueAt, later.AddMilliseconds(-2), later.AddMilliseconds(2));

        // The same (tenant, kind, ref) replaces the due time: still one row.
        var earlier = Past;
        await ScheduleAsync(t, kind, refId, earlier);
        var replaced = await RowAsync(t, kind, refId);
        Assert.Equal(future.Id, replaced.Id);
        Assert.InRange(replaced.DueAt, earlier.AddMilliseconds(-2), earlier.AddMilliseconds(2));

        await scheduler.DrainAsync();
        Assert.Single(handler.Runs);
        Assert.NotNull((await RowAsync(t, kind, refId)).CompletedAt);

        // Rescheduling a completed job revives it: CompletedAt cleared, Attempts reset, and it runs again.
        await ScheduleAsync(t, kind, refId, Past);
        var revived = await RowAsync(t, kind, refId);
        Assert.Null(revived.CompletedAt);
        Assert.Equal(0, revived.Attempts);
        await scheduler.DrainAsync();
        Assert.Equal(2, handler.Runs.Count);
        Assert.Equal(1, handler.Runs.Last().Job.Attempts);
    }

    [Fact]
    public async Task Cancelled_job_never_runs()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Cancel " + Unique());
        var kind = NewKind("cancel");
        var refId = Guid.NewGuid();
        var kept = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, Past);
        await ScheduleAsync(t, kind, kept, Past);
        await CancelAsync(t, kind, refId);

        var handler = new RecordingHandler(kind);
        await using var scheduler = NewScheduler(handler);
        await scheduler.DrainAsync();

        Assert.Equal([kept], handler.Runs.Select(r => r.Job.RefId));
        Assert.Empty(await RowsAsync(t, kind, refId));

        // Cancelling in another tenant's context does not touch this tenant's job.
        var (other, _) = await TestData.SeedTenantAsync(Sql, "Cancel other " + Unique());
        var refB = Guid.NewGuid();
        await ScheduleAsync(t, kind, refB, DateTime.UtcNow.AddHours(1));
        await CancelAsync(other, kind, refB);
        Assert.Single(await RowsAsync(t, kind, refB));
    }

    [Fact]
    public async Task Expired_lease_is_reclaimed()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Lease " + Unique());
        var kind = NewKind("lease");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, Past);
        var id = (await RowAsync(t, kind, refId)).Id;

        // A worker claims it with a one-second lease and then "crashes" (never completes or fails it).
        DateTime crashedLease;
        await using (var crashed = await Db.OpenAsync(Sql.SchedulerConnectionString))
        {
            var claimed = await ClaimAsync(crashed, 50, leaseSeconds: 1);
            var mine = Assert.Single(claimed, c => c.Id == id);
            Assert.Equal((t, kind, refId, 1), (mine.TenantId, mine.Kind, mine.RefId, mine.Attempts));
            crashedLease = mine.LeaseUntil;
        }

        var leased = await RowAsync(t, kind, refId);
        Assert.NotNull(leased.LeaseUntil);
        Assert.Equal(1, leased.Attempts);

        // While the lease holds nobody else gets it.
        var handler = new RecordingHandler(kind);
        await using var scheduler = NewScheduler(handler);
        await scheduler.DrainAsync();
        Assert.Empty(handler.Runs);

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await scheduler.DrainAsync();

        var run = Assert.Single(handler.Runs);
        Assert.Equal(2, run.Job.Attempts);
        Assert.NotNull((await RowAsync(t, kind, refId)).CompletedAt);

        // The crashed worker's late completion or failure (its token: attempt 1, its lease) cannot touch the row any more.
        await using var late = await Db.OpenAsync(Sql.SchedulerConnectionString);
        await FailAsync(late, id, 1, crashedLease, DateTime.UtcNow.AddHours(1));
        await CompleteAsync(late, id, 1, crashedLease);
        var after = await RowAsync(t, kind, refId);
        Assert.NotNull(after.CompletedAt);
        Assert.Equal(2, after.Attempts);
    }

    [Fact]
    public async Task Failure_backs_off_then_fails_after_10()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Backoff " + Unique());
        var kind = NewKind("backoff");
        var refId = Guid.NewGuid();
        var marker = "sched-" + Unique();
        await ScheduleAsync(t, kind, refId, Past);

        // The handler writes a row and then throws: the write must roll back with the failure.
        var handler = new RecordingHandler(kind, async (_, db, ct) =>
        {
            db.Add(new TenantSetting { TenantId = t, Key = marker + "-" + Guid.NewGuid().ToString("N")[..6], Value = "x" });
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("boom with customer@example.test");
        });
        // A shifted clock proves the retry time comes from the injected TimeProvider, not from SQL or DateTime.UtcNow.
        var time = new ShiftableTimeProvider();
        time.Advance(TimeSpan.FromDays(3));
        await using var scheduler = NewScheduler([handler], time);

        int[] expectedMinutes = [1, 2, 4, 8, 16, 32, 60, 60, 60];
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            var id = (await RowAsync(t, kind, refId)).Id;
            if (attempt > 1)
                await MakeDueAsync(id);

            var before = time.GetUtcNow().UtcDateTime;
            await scheduler.DrainAsync();
            var after = time.GetUtcNow().UtcDateTime;

            Assert.Equal(attempt, handler.Runs.Count);
            var row = await RowAsync(t, kind, refId);
            Assert.Equal(attempt, row.Attempts);
            Assert.Null(row.LeaseUntil);
            Assert.Null(row.CompletedAt);
            if (attempt < 10)
            {
                Assert.Null(row.FailedAt);
                var backoff = TimeSpan.FromMinutes(expectedMinutes[attempt - 1]);
                Assert.InRange(row.DueAt, before + backoff - TimeSpan.FromMilliseconds(2), after + backoff + TimeSpan.FromMilliseconds(2));
            }
            else
            {
                Assert.NotNull(row.FailedAt);
            }
        }

        // Given up: never claimed again, even when due.
        await MakeDueAsync((await RowAsync(t, kind, refId)).Id);
        await scheduler.DrainAsync();
        Assert.Equal(10, handler.Runs.Count);

        // TenantSetting is under RLS: count as the tenant (Schedule_rolls_back_with_business_transaction shows a committed row is seen).
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(0, await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE [Key] LIKE @k", ("@k", marker + "%")));

        var entries = scheduler.Logger.Entries.Where(e => e.Message.Contains(kind, StringComparison.Ordinal)).ToList();
        Assert.Contains(entries, e => e.Level == LogLevel.Error);
        // Logs carry the exception type, never its message (which can hold PII), and no exception object a sink would print.
        Assert.DoesNotContain(scheduler.Logger.Entries, e => e.Message.Contains("customer@example.test", StringComparison.Ordinal));
        Assert.DoesNotContain(scheduler.Logger.Entries, e => e.Exception is not null);
    }

    /// <summary>A real SqlException 1205 (they cannot be constructed): two dp_app sessions deadlocking on two of the tenant's settings.</summary>
    private async Task<SqlException> CaptureDeadlockAsync(Guid tenantId)
    {
        var x = new TenantSetting { TenantId = tenantId, Key = "dl-x-" + Unique(), Value = "0" };
        var y = new TenantSetting { TenantId = tenantId, Key = "dl-y-" + Unique(), Value = "0" };
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.AddRange(x, y);
            await db.SaveChangesAsync();
        }

        const string update = "UPDATE platform.TenantSetting SET Value = @v WHERE Id = @id";
        await using var c1 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await using var c2 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await Db.ExecAsync(c1, "SET DEADLOCK_PRIORITY LOW; BEGIN TRAN;");
        await Db.ExecAsync(c1, update, ("@v", "1"), ("@id", x.Id));
        await Db.ExecAsync(c2, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRAN;");
        await Db.ExecAsync(c2, update, ("@v", "2"), ("@id", y.Id));
        var t2 = Task.Run(async () =>
        {
            await Db.ExecAsync(c2, update, ("@v", "2"), ("@id", x.Id));
            await Db.ExecAsync(c2, "ROLLBACK");
        });
        await Task.Delay(300);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(c1, update, ("@v", "1"), ("@id", y.Id)));
        await t2;
        Assert.Equal(1205, e.Number);
        return e;
    }

    [Fact]
    public async Task Deadlock_victim_is_released_without_counting_the_attempt()
    {
        // Task 16 fix round 1 (I2): a 1205 is transient (ConsumerHost's classifier): the job is released, not failed with backoff.
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Deadlock " + Unique());
        var deadlock = await CaptureDeadlockAsync(t);
        var kind = NewKind("deadlock");
        var refId = Guid.NewGuid();
        var due = Past;
        await ScheduleAsync(t, kind, refId, due);
        var throws = 2;
        var handler = new RecordingHandler(kind, (_, _, _) => Interlocked.Decrement(ref throws) >= 0 ? throw deadlock : Task.CompletedTask);
        await using var scheduler = NewScheduler(handler);

        for (var i = 1; i <= 2; i++)
        {
            await scheduler.Host.RunOnceAsync(Ct);
            var row = await RowAsync(t, kind, refId);
            Assert.Equal(i, handler.Runs.Count(r => r.Job.RefId == refId));
            Assert.Equal((0, (DateTime?)null, (DateTime?)null, (DateTime?)null), (row.Attempts, row.LeaseUntil, row.CompletedAt, row.FailedAt));
            Assert.InRange(row.DueAt, due.AddMilliseconds(-2), due.AddMilliseconds(2)); // still due: claimable again at once
        }

        Assert.Contains(scheduler.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(kind, StringComparison.Ordinal)
            && e.Message.Contains("SqlException #1205", StringComparison.Ordinal));

        // The next claim runs it for real and completes it.
        await scheduler.Host.RunOnceAsync(Ct);
        var done = await RowAsync(t, kind, refId);
        Assert.Equal(1, done.Attempts);
        Assert.NotNull(done.CompletedAt);
    }

    [Fact]
    public async Task Transient_failure_older_than_the_cap_counts_the_attempt()
    {
        // Fix round 2: a release leaves DueAt alone, so (claim time - DueAt) is how long the job has been failing transiently. Past
        // MaxTransientAge (default 15 min) the failure is counted like any other: attempt kept, backoff, and in the end given up.
        Assert.Equal(TimeSpan.FromMinutes(15), new SchedulerOptions().MaxTransientAge);
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Transient cap " + Unique());
        var deadlock = await CaptureDeadlockAsync(t);
        var kind = NewKind("transientcap");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, DateTime.UtcNow.AddMinutes(-20));
        var handler = new RecordingHandler(kind, (_, _, _) => throw deadlock);
        await using var scheduler = NewScheduler(handler);

        var before = DateTime.UtcNow;
        await scheduler.Host.RunOnceAsync(Ct);
        var after = DateTime.UtcNow;

        var row = await RowAsync(t, kind, refId);
        Assert.Equal(1, handler.Runs.Count(r => r.Job.RefId == refId));
        Assert.Equal((1, (DateTime?)null, (DateTime?)null, (DateTime?)null), (row.Attempts, row.LeaseUntil, row.CompletedAt, row.FailedAt));
        var backoff = SchedulerHost.Backoff(1);
        Assert.InRange(row.DueAt, before + backoff - TimeSpan.FromMilliseconds(2), after + backoff + TimeSpan.FromMilliseconds(2));

        // The cap is validated like the other scheduler options.
        Assert.Throws<InvalidOperationException>(() => new SchedulerOptions { MaxTransientAge = TimeSpan.Zero }.Validate());
    }

    [Fact]
    public async Task Job_whose_tenth_claim_never_settles_is_given_up_not_reclaimed()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Crashloop " + Unique());
        var kind = NewKind("crashloop");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, Past);
        var id = (await RowAsync(t, kind, refId)).Id;
        // Its 10th claim's worker died (e.g. the handler crashes the process): leased, never completed or failed, lease now expired.
        await Db.ExecAsync(Sql.AdminConnectionString,
            "UPDATE platform.ScheduledJob SET Attempts = 10, LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE Id = @i", ("@i", id));

        await using (var conn = await Db.OpenAsync(Sql.SchedulerConnectionString))
            Assert.DoesNotContain(await ClaimAsync(conn, 1000, 120), c => c.Id == id);

        var row = await RowAsync(t, kind, refId);
        Assert.NotNull(row.FailedAt);
        Assert.Null(row.LeaseUntil);
        Assert.Equal(10, row.Attempts);
    }

    [Fact]
    public async Task Unknown_kind_retries_with_backoff_then_fails_after_10()
    {
        // Ruling R10: a kind no handler runs (e.g. a worker of an older version during a rolling deploy) is retried like a failure.
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Unknown " + Unique());
        var kind = NewKind("unknown");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, Past);

        var time = new ShiftableTimeProvider();
        time.Advance(TimeSpan.FromDays(2));
        await using var scheduler = NewScheduler([new RecordingHandler(NewKind("other"))], time);
        List<(LogLevel Level, string Message, Exception? Exception)> Mine() =>
            scheduler.Logger.Entries.Where(e => e.Message.Contains(kind, StringComparison.Ordinal)).ToList();

        int[] expectedMinutes = [1, 2, 4, 8, 16, 32, 60, 60, 60];
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            if (attempt > 1)
                await MakeDueAsync((await RowAsync(t, kind, refId)).Id);

            var before = time.GetUtcNow().UtcDateTime;
            await scheduler.DrainAsync();
            var after = time.GetUtcNow().UtcDateTime;

            var row = await RowAsync(t, kind, refId);
            Assert.Equal(attempt, row.Attempts);
            Assert.Null(row.LeaseUntil);
            Assert.Null(row.CompletedAt);
            var logs = Mine();
            if (attempt < 10)
            {
                Assert.Null(row.FailedAt);
                var backoff = TimeSpan.FromMinutes(expectedMinutes[attempt - 1]);
                Assert.InRange(row.DueAt, before + backoff - TimeSpan.FromMilliseconds(2), after + backoff + TimeSpan.FromMilliseconds(2));
                Assert.Equal(attempt, logs.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("no handler for kind", StringComparison.Ordinal)));
                Assert.DoesNotContain(logs, e => e.Level == LogLevel.Error);
            }
            else
            {
                Assert.NotNull(row.FailedAt);
                Assert.Single(logs, e => e.Level == LogLevel.Error && e.Message.Contains("no handler for kind", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task Late_job_in_a_batch_never_runs_on_two_hosts_at_once()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "LateLease " + Unique());
        var kind = NewKind("latelease");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        // Far in the past, so these two are the oldest due jobs and fill host A's batch of 2.
        await ScheduleAsync(t, kind, first, DateTime.UtcNow.AddDays(-30).AddSeconds(-1));
        await ScheduleAsync(t, kind, second, DateTime.UtcNow.AddDays(-30));

        // Every run takes 2.5 s of a 4 s lease: the second job of A's batch would start ~2.5 s in, past what is left of the shared lease.
        var running = new ConcurrentDictionary<Guid, int>();
        var maxConcurrent = new ConcurrentDictionary<Guid, int>();
        var firstStarted = new TaskCompletionSource();
        var handler = new RecordingHandler(kind, async (job, _, ct) =>
        {
            var now = running.AddOrUpdate(job.RefId, 1, (_, n) => n + 1);
            maxConcurrent.AddOrUpdate(job.RefId, now, (_, m) => Math.Max(m, now));
            if (job.RefId == first) firstStarted.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(2.5), ct); }
            finally { running.AddOrUpdate(job.RefId, 0, (_, n) => n - 1); }
        });
        void Short(SchedulerOptions o)
        {
            o.LeaseDuration = TimeSpan.FromSeconds(4);
            o.LeaseMargin = TimeSpan.FromMilliseconds(500);
            o.MinimumRunTime = TimeSpan.FromSeconds(1);
        }

        await using var a = NewScheduler([handler], batchSize: 2, configure: Short);
        await using var b = NewScheduler([handler], batchSize: 2, configure: Short);
        var runA = a.Host.RunOnceAsync(Ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Host B keeps polling, as another worker would, until both jobs are complete.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await b.Host.RunOnceAsync(Ct);
            if (runA.IsCompleted
                && (await RowAsync(t, kind, first)).CompletedAt is not null
                && (await RowAsync(t, kind, second)).CompletedAt is not null)
                break;
            await Task.Delay(200);
        }
        await runA;

        Assert.All(maxConcurrent, kv => Assert.Equal(1, kv.Value));
        Assert.Single(handler.Runs, r => r.Job.RefId == first);
        var secondRun = Assert.Single(handler.Runs, r => r.Job.RefId == second);
        // A released it without counting an attempt, so B's claim is attempt 1.
        Assert.Equal(1, secondRun.Job.Attempts);
        Assert.NotNull((await RowAsync(t, kind, first)).CompletedAt);
        Assert.NotNull((await RowAsync(t, kind, second)).CompletedAt);
    }

    [Fact]
    public async Task Reschedule_while_leased_invalidates_the_old_claim_token()
    {
        // Ruling R12: the claim token is (Attempts, LeaseUntil); rescheduling resets Attempts, so Attempts alone would collide.
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Token " + Unique());
        var kind = NewKind("token");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, Past);
        var id = (await RowAsync(t, kind, refId)).Id;

        await using var conn = await Db.OpenAsync(Sql.SchedulerConnectionString);
        var old = Assert.Single(await ClaimAsync(conn, 1000, 120), c => c.Id == id);
        await ScheduleAsync(t, kind, refId, Past);
        await Task.Delay(20); // a distinct lease end
        var current = Assert.Single(await ClaimAsync(conn, 1000, 120), c => c.Id == id);
        Assert.Equal(1, old.Attempts);
        Assert.Equal(1, current.Attempts);
        Assert.NotEqual(old.LeaseUntil, current.LeaseUntil);

        // The old run's completion and failure change nothing.
        await CompleteAsync(conn, id, old.Attempts, old.LeaseUntil);
        await FailAsync(conn, id, old.Attempts, old.LeaseUntil, DateTime.UtcNow.AddHours(1));
        var row = await RowAsync(t, kind, refId);
        Assert.Null(row.CompletedAt);
        Assert.Null(row.FailedAt);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(current.LeaseUntil, row.LeaseUntil);

        // The current claim still settles.
        await CompleteAsync(conn, id, current.Attempts, current.LeaseUntil);
        Assert.NotNull((await RowAsync(t, kind, refId)).CompletedAt);
    }

    [Fact]
    public async Task App_login_cannot_read_or_claim_jobs()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Deny " + Unique());
        var kind = NewKind("deny");
        var refId = Guid.NewGuid();
        await ScheduleAsync(t, kind, refId, DateTime.UtcNow.AddHours(1));
        var id = (await RowAsync(t, kind, refId)).Id;

        async Task Denied(string connectionString, Guid? tenant, string sql)
        {
            await using var conn = await Db.OpenAsync(connectionString, tenant);
            var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, sql, ("@i", id), ("@t", t)));
            Assert.True(ex.Number == 229, $"{sql}: expected 229, got {ex.Number}");
        }

        // dp_app (and dp_platform, its member): only usp_ScheduleJob / usp_CancelJob.
        foreach (var cs in new[] { Sql.AppConnectionString, Sql.PlatformConnectionString })
        {
            await Denied(cs, t, "SELECT COUNT(*) FROM platform.ScheduledJob");
            await Denied(cs, t, "UPDATE platform.ScheduledJob SET DueAt = SYSUTCDATETIME() WHERE Id = @i");
            await Denied(cs, t, "DELETE platform.ScheduledJob WHERE Id = @i");
            await Denied(cs, t, "INSERT platform.ScheduledJob (Id, TenantId, Kind, RefId, DueAt, Attempts, CreatedAt) VALUES (NEWID(), @t, N'x', NEWID(), SYSUTCDATETIME(), 0, SYSUTCDATETIME())");
            await Denied(cs, t, "EXEC platform.usp_ClaimDueJobs @Batch = 50, @LeaseSeconds = 120");
            await Denied(cs, t, "EXEC platform.usp_CompleteJob @Id = @i, @Attempts = 0, @LeaseUntil = '2030-01-01'");
            await Denied(cs, t, "EXEC platform.usp_FailJob @Id = @i, @Attempts = 0, @LeaseUntil = '2030-01-01', @RetryAt = '2030-01-01'");
            await Denied(cs, t, "EXEC platform.usp_ReleaseJob @Id = @i, @Attempts = 0, @LeaseUntil = '2030-01-01'");
        }

        // dp_scheduler: only the claim/complete/fail procedures; it neither reads the table nor schedules.
        await Denied(Sql.SchedulerConnectionString, null, "SELECT COUNT(*) FROM platform.ScheduledJob");
        await Denied(Sql.SchedulerConnectionString, null, "UPDATE platform.ScheduledJob SET DueAt = SYSUTCDATETIME() WHERE Id = @i");
        await Denied(Sql.SchedulerConnectionString, t, "EXEC platform.usp_ScheduleJob @Kind = N'x', @RefId = @i, @DueAt = '2030-01-01'");
        await Denied(Sql.SchedulerConnectionString, t, "EXEC platform.usp_CancelJob @Kind = N'x', @RefId = @i");
        await Denied(Sql.SchedulerConnectionString, null, "SELECT COUNT(*) FROM platform.Tenant");

        Assert.Single(await RowsAsync(t, kind, refId));
    }

    [Fact]
    public async Task Scheduler_role_holds_exactly_the_claim_procedures()
    {
        var permissions = (await Db.QueryAsync(Sql.AdminConnectionString, """
                SELECT p.state_desc COLLATE DATABASE_DEFAULT + ' ' + p.permission_name COLLATE DATABASE_DEFAULT + ' '
                       + ISNULL(OBJECT_SCHEMA_NAME(p.major_id) + '.' + OBJECT_NAME(p.major_id), p.class_desc COLLATE DATABASE_DEFAULT)
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_scheduler');
                """))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
        [
            "GRANT EXECUTE platform.usp_ClaimDueJobs",
            "GRANT EXECUTE platform.usp_CompleteJob",
            "GRANT EXECUTE platform.usp_FailJob",
            "GRANT EXECUTE platform.usp_ReleaseJob",
        ], permissions);

        // usp_ApplyGrants refuses anything more (50073) and a role membership (50027).
        await Db.ExecAsync(Sql.AdminConnectionString, "GRANT SELECT ON OBJECT::platform.ScheduledJob TO dp_scheduler;");
        try
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;"));
            Assert.Equal(50073, ex.Number);
            Assert.Contains("[platform].[ScheduledJob]", ex.Message);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "REVOKE SELECT ON OBJECT::platform.ScheduledJob FROM dp_scheduler;");
        }

        await Db.ExecAsync(Sql.AdminConnectionString, "ALTER ROLE db_datareader ADD MEMBER dp_scheduler;");
        try
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;"));
            Assert.Equal(50027, ex.Number);
            Assert.Contains("dp_scheduler in db_datareader", ex.Message);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "ALTER ROLE db_datareader DROP MEMBER dp_scheduler;");
        }

        await Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;");
    }

    [Fact]
    public async Task Schedule_without_tenant_throws_50070()
    {
        await using var db = TenantScope.Create(Sql, null);
        var scheduler = new SqlJobScheduler(db);

        var schedule = await Assert.ThrowsAsync<SqlException>(() => scheduler.ScheduleAsync(NewKind("notenant"), Guid.NewGuid(), Past, Ct));
        Assert.Equal(50070, schedule.Number);
        var cancel = await Assert.ThrowsAsync<SqlException>(() => scheduler.CancelAsync(NewKind("notenant"), Guid.NewGuid(), Ct));
        Assert.Equal(50070, cancel.Number);
    }

    [Fact]
    public async Task Schedule_rolls_back_with_business_transaction()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Tx " + Unique());
        var kind = NewKind("tx");
        var rolledBack = Guid.NewGuid();
        var committed = Guid.NewGuid();
        var keyRolledBack = "sched-rb-" + Unique();
        var keyCommitted = "sched-ok-" + Unique();

        await using (var db = TenantScope.Create(Sql, t))
        {
            var scheduler = new SqlJobScheduler(db);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            db.Add(new TenantSetting { TenantId = t, Key = keyRolledBack, Value = "x" });
            await db.SaveChangesAsync(Ct);
            await scheduler.ScheduleAsync(kind, rolledBack, Past, Ct);
            await tx.RollbackAsync(Ct);
        }

        await using (var db = TenantScope.Create(Sql, t))
        {
            var scheduler = new SqlJobScheduler(db);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await scheduler.ScheduleAsync(kind, committed, DateTime.UtcNow.AddHours(1), Ct);
            db.Add(new TenantSetting { TenantId = t, Key = keyCommitted, Value = "x" });
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Empty(await RowsAsync(t, kind, rolledBack));
        Assert.Single(await RowsAsync(t, kind, committed));
        // TenantSetting is under RLS: count as the tenant.
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal(0, await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE [Key] = @k", ("@k", keyRolledBack)));
        Assert.Equal(1, await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE [Key] = @k", ("@k", keyCommitted)));
    }

    [Fact]
    public async Task Concurrent_schedulers_never_double_claim()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Concurrent " + Unique());
        var kind = NewKind("concurrent");
        var refs = Enumerable.Range(0, 120).Select(_ => Guid.NewGuid()).ToList();
        await using (var db = TenantScope.Create(Sql, t))
        {
            var jobs = new SqlJobScheduler(db);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            foreach (var r in refs)
                await jobs.ScheduleAsync(kind, r, Past, Ct);
            await tx.CommitAsync(Ct);
        }

        // Four hosts with small batches race over the same rows; each job must be handled exactly once.
        var handler = new RecordingHandler(kind);
        var schedulers = Enumerable.Range(0, 4).Select(_ => NewScheduler([handler], batchSize: 7)).ToList();
        try
        {
            using var start = new Barrier(schedulers.Count);
            await Task.WhenAll(schedulers.Select(s => Task.Run(async () =>
            {
                start.SignalAndWait();
                await s.DrainAsync();
            })));
        }
        finally
        {
            foreach (var s in schedulers) await s.DisposeAsync();
        }

        var handled = handler.Runs.Select(r => r.Job.RefId).ToList();
        Assert.Equal(refs.Count, handled.Count);
        Assert.Equal(refs.Order(), handled.Order());
        Assert.All(handler.Runs, r => Assert.Equal(1, r.Job.Attempts));
        Assert.Equal(refs.Count, await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND CompletedAt IS NOT NULL AND Attempts = 1", ("@t", t), ("@k", kind)));
    }

    [Fact]
    public void Workers_host_runs_the_scheduler_only_when_its_login_is_configured()
    {
        IHost Build(string? scheduler, string[] args) => WorkersHost.CreateBuilder(args, new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
            ["ConnectionStrings:App"] = Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = scheduler,
            ["ConnectionStrings:KillSwitch"] = scheduler is null ? null : Sql.KillSwitchConnectionString,
            // Plan 4 Task 15: outside Development the Workers choose their KEK at startup, as the API does (the run's test KEK, explicitly allowed).
            ["Security:Kek:Provider"] = "Local",
            ["Security:AllowLocalKek"] = "true",
            ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = "t" + Unique(),
        }).Build();

        using (var with = Build(Sql.SchedulerConnectionString, []))
        {
            Assert.Contains(with.Services.GetServices<IHostedService>(), s => s is SchedulerHost);
            using var scope = with.Services.CreateScope();
            Assert.IsType<SqlJobScheduler>(scope.ServiceProvider.GetRequiredService<IJobScheduler>());
        }

        // Optional in Development only (outside it, WorkersStartupValidation requires it; see StartupValidationTests).
        using var without = Build(null, ["--environment=Development"]);
        Assert.DoesNotContain(without.Services.GetServices<IHostedService>(), s => s is SchedulerHost);
    }
}
