using DealerPlatform.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Messaging.Scheduling;

/// <summary>A claimed job, as its handler sees it. <see cref="Attempts"/> counts this run (1 on the first).</summary>
public sealed record ScheduledJobContext(Guid Id, Guid TenantId, string Kind, Guid RefId, int Attempts, Guid CorrelationId);

/// <summary>
/// Runs the due jobs of one <see cref="Kind"/> (see <c>IJobScheduler</c>). Registered SCOPED with
/// <see cref="ScheduledJobHandlerServiceCollectionExtensions.AddScheduledJobHandler{THandler}"/>: <c>SchedulerHost</c> (DealerPlatform.Workers) creates one DI
/// scope per job whose tenant context is the job's tenant, so the handler and anything it resolves see only that tenant (dp_app, RLS).
/// <para>
/// Handlers must be idempotent: a job whose worker dies before completing it (even after its commit) is claimed and run again.
/// </para>
/// </summary>
public interface IScheduledJobHandler
{
    /// <summary>The job kind this handler runs (1-64 characters, unique among handlers).</summary>
    string Kind { get; }

    /// <summary>
    /// Runs inside one transaction on <paramref name="db"/> (the job's tenant); the host saves the context and commits after this
    /// returns, then marks the job complete. Do not commit or roll back. Throwing rolls back and retries the job with backoff
    /// (1 min doubling to 1 h); after 10 attempts it is given up. <paramref name="ct"/> is cancelled at shutdown and when the run
    /// approaches the end of what is left of its batch's lease (see <c>SchedulerHost</c> (DealerPlatform.Workers)).
    /// </summary>
    Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct);
}

/// <summary>Registration of <see cref="IScheduledJobHandler"/>s.</summary>
public static class ScheduledJobHandlerServiceCollectionExtensions
{
    /// <summary>Adds a scoped handler; <c>SchedulerHost</c> (DealerPlatform.Workers) dispatches jobs of its <see cref="IScheduledJobHandler.Kind"/> to it.</summary>
    public static IServiceCollection AddScheduledJobHandler<THandler>(this IServiceCollection services)
        where THandler : class, IScheduledJobHandler
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IScheduledJobHandler, THandler>());
        return services;
    }
}
