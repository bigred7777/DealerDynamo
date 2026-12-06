using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Messaging.Scheduling;

/// <summary>
/// Schedules background jobs for the CURRENT tenant (the one in the scope's <c>PlatformDbContext</c> SESSION_CONTEXT): follow-up steps,
/// reminders, campaign sends, SLA alerts. A job is identified by (tenant, <c>kind</c>, <c>refId</c>): scheduling the same pair again
/// replaces its due time (and revives it if it already ran or gave up); cancelling removes it.
/// <para>
/// Both calls run on the scope's <c>PlatformDbContext</c> connection and inside its current transaction, so a schedule commits or rolls
/// back with the business change made in that transaction. Scoped. The Workers' <c>SchedulerHost</c> runs due jobs with the
/// <see cref="IScheduledJobHandler"/> registered for their kind; handlers must be idempotent (a job can run twice after a lease expires).
/// </para>
/// </summary>
public interface IJobScheduler
{
    /// <summary>Schedules (or reschedules) the job; <paramref name="kind"/> is 1-64 characters, <paramref name="dueAtUtc"/> is UTC.</summary>
    /// <exception cref="Microsoft.Data.SqlClient.SqlException">Number 50070 when the context has no tenant.</exception>
    Task ScheduleAsync(string kind, Guid refId, DateTime dueAtUtc, CancellationToken ct);

    /// <summary>Removes the job if it exists (whatever its state).</summary>
    /// <exception cref="Microsoft.Data.SqlClient.SqlException">Number 50070 when the context has no tenant.</exception>
    Task CancelAsync(string kind, Guid refId, CancellationToken ct);
}

/// <summary>DI registration of <see cref="IJobScheduler"/>.</summary>
public static class JobSchedulerServiceCollectionExtensions
{
    /// <summary>Registers <see cref="SqlJobScheduler"/> as the scoped <see cref="IJobScheduler"/> (needs a scoped <c>PlatformDbContext</c>).</summary>
    public static IServiceCollection AddJobScheduler(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IJobScheduler, SqlJobScheduler>();
        return services;
    }
}
