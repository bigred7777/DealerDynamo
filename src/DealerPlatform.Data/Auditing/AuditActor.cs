namespace DealerPlatform.Data.Auditing;

/// <summary>
/// Who is acting, in tier terms, and why (Plan 4 Task 3, spec 7.5: "audit adds the actor tier and a Reason"). Set on a
/// <see cref="PlatformDbContext.AuditActor"/> for the duration of a write; <see cref="Interceptors.AuditInterceptor"/> and
/// <see cref="Interceptors.AuditExtensions.AuditActionAsync"/> stamp it onto every <c>platform.AuditLog</c> row they write
/// (<c>ActorTier</c>, <c>Reason</c>). Null (the default) leaves both columns null, as for every write before Plan 4.
/// <see cref="Tier"/> is a tier name (Dealer, Operator, System: the settings catalog's <c>EditableBy</c>); the data layer does not
/// interpret it. <see cref="Reason"/> is free text an operator typed: never a secret, never personal data by convention.
/// </summary>
public sealed record AuditActor
{
    /// <summary>Width of platform.AuditLog.ActorTier.</summary>
    public const int MaxTierLength = 16;

    /// <summary>Width of platform.AuditLog.Reason.</summary>
    public const int MaxReasonLength = 500;

    public AuditActor(string tier, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tier);
        if (tier.Length > MaxTierLength)
            throw new ArgumentException($"An actor tier is at most {MaxTierLength} characters.", nameof(tier));
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason?.Length > MaxReasonLength)
            throw new ArgumentException($"An audit reason is at most {MaxReasonLength} characters.", nameof(reason));
        Tier = tier;
        Reason = reason;
    }

    public string Tier { get; }

    public string? Reason { get; }
}

/// <summary>
/// Sets <see cref="PlatformDbContext.AuditActor"/> for a block and restores the previous value on dispose, so a writer never leaves its
/// tier and reason on a context that later writes something else (<see cref="AuditActorExtensions.BeginAuditActor"/>).
/// </summary>
public readonly struct AuditActorScope : IDisposable
{
    private readonly PlatformDbContext _db;
    private readonly AuditActor? _previous;

    internal AuditActorScope(PlatformDbContext db, AuditActor actor)
    {
        _db = db;
        _previous = db.AuditActor;
        db.AuditActor = actor;
    }

    public void Dispose()
    {
        if (_db is not null)
            _db.AuditActor = _previous;
    }
}

public static class AuditActorExtensions
{
    /// <summary>Stamps <paramref name="actor"/> on the audit rows <paramref name="db"/> writes until the returned scope is disposed.</summary>
    public static AuditActorScope BeginAuditActor(this PlatformDbContext db, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(actor);
        return new AuditActorScope(db, actor);
    }
}
