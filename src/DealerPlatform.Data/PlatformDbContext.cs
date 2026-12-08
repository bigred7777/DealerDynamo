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
    /// The actor tier and reason stamped onto the audit rows this context writes while set (see <see cref="AuditActor"/>). Null by
    /// default. A writer sets it around its save and restores the previous value afterwards (<c>SettingsService</c> does).
    /// </summary>
    public AuditActor? AuditActor { get; set; }

    /// <summary>
    /// A new, independent context for the same tenant, user, request info and correlation, built from the options this one was given
    /// (connection string and login, host interceptors; <see cref="OnConfiguring"/> adds its own per-instance interceptors, so the tenant's
    /// <c>SESSION_CONTEXT</c> is set the same way). It opens its own connection, so its transactions commit independently of any
    /// transaction open on this context (Plan 4 Task 1: a message send commits its claim and its outcome while the consumer or job host's
    /// transaction is still open). The caller disposes it.
    /// </summary>
    /// <exception cref="InvalidOperationException">This context was built on an explicit <c>DbConnection</c> (a sibling would share it,
    /// and with it this context's transaction), or is a derived type built with its own typed options.</exception>
    public PlatformDbContext CreateSibling() => CreateSiblingFactory()();

    /// <summary>
    /// <see cref="CreateSibling"/> as a factory that captures what it needs now, so it keeps working after this context is disposed.
    /// Checked when created (same exceptions).
    /// </summary>
    public Func<PlatformDbContext> CreateSiblingFactory()
    {
        if (_options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault()?.Connection is not null)
            throw new InvalidOperationException(
                "This context was built on an explicit connection; a sibling would share it. Build it from a connection string to open siblings.");
        if (_options.ContextType != typeof(PlatformDbContext))
            throw new InvalidOperationException("Siblings can only be opened for a context built with PlatformDbContext options.");
        var (options, tenant, requestInfo, correlation) = (_options, Tenant, RequestInfo, Correlation);
        return () => new PlatformDbContext(options, tenant, requestInfo, correlation);
    }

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
