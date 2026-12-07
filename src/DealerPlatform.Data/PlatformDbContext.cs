using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DealerPlatform.Data;

public class PlatformDbContext : DbContext
{
    public PlatformDbContext(
        DbContextOptions<PlatformDbContext> options, ITenantContext tenant,
        IRequestInfo? requestInfo = null, ICorrelationContext? correlation = null)
        : this((DbContextOptions)options, tenant, requestInfo, correlation)
    {
    }

    /// <summary>For derived contexts (tests) that carry their own typed options.</summary>
    protected PlatformDbContext(
        DbContextOptions options, ITenantContext tenant, IRequestInfo? requestInfo = null, ICorrelationContext? correlation = null)
        : base(options)
    {
        _options = options;
        Tenant = tenant;
        RequestInfo = requestInfo;
        Correlation = correlation;
        Outbox = new OutboxCapture(this);
    }

    private readonly DbContextOptions _options;

    public ITenantContext Tenant { get; }
    public IRequestInfo? RequestInfo { get; }
    public ICorrelationContext? Correlation { get; }

    /// <summary>Enqueues integration events in this unit of work (transactional outbox).</summary>
    public IOutbox Outbox { get; }

    /// <summary>
    /// A new, independent context for the same tenant, user, request info and correlation, built from the options this one was given
    /// (connection string and login, host interceptors; <see cref="OnConfiguring"/> adds its own per-instance interceptors, so the tenant's
    /// <c>SESSION_CONTEXT</c> is set the same way). It opens its own connection, so its transactions commit independently of any
    /// transaction open on this context (Plan 4 Task 1: a message send commits its claim and its outcome while the consumer or job host's
    /// transaction is still open). Only for a context created as a <see cref="PlatformDbContext"/> (not a derived type). The caller disposes it.
    /// </summary>
    public PlatformDbContext CreateSibling() => new(_options, Tenant, RequestInfo, Correlation);

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // The tenant interceptor is per instance: a pooled context would carry one request's tenant into the next.
        if (optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.MaxPoolSize is not null)
            throw new InvalidOperationException("PlatformDbContext must not be pooled");

        // Soft delete first, so the denied-column check sees the final set of modified columns and the audit sees soft deletes as such.
        optionsBuilder.AddInterceptors(
            new TenantSessionInterceptor(Tenant), new SoftDeleteInterceptor(), new DeniedColumnInterceptor(), new AuditInterceptor());
        // Failure events carry SQL Server's message, which can quote contact points (final review I1). Derived contexts inherit this.
        EfFailureLogging.SuppressFailureEvents(optionsBuilder);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PlatformDbContext).Assembly);
        Seed.ReferenceData.Apply(modelBuilder);
        ModelConventions.Apply(modelBuilder); // must stay last
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampAudit();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampAudit();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void StampAudit()
    {
        // The ledger is written only by accounting.usp_PostJournalEntry (LedgerPosting); EF maps it read-only.
        var ledger = ChangeTracker.Entries<ILedgerRow>().FirstOrDefault(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (ledger is not null)
            throw new InvalidOperationException(
                $"{ledger.Entity.GetType().Name} is read-only in EF: post through LedgerPosting.PostJournalEntryAsync, correct with a reversing entry.");

        var now = DateTime.UtcNow;
        var user = Tenant.UserId;
        foreach (var entry in ChangeTracker.Entries<Entity>())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.Entity.CreatedAt = now;
                    entry.Entity.CreatedBy = user;
                    entry.Entity.UpdatedAt = now;
                    entry.Entity.UpdatedBy = user;
                    break;
                case EntityState.Modified:
                    entry.Property(e => e.CreatedAt).IsModified = false;
                    entry.Property(e => e.CreatedBy).IsModified = false;
                    entry.Entity.UpdatedAt = now;
                    entry.Entity.UpdatedBy = user;
                    break;
            }
        }
    }
}
