namespace DealerPlatform.Api.Auth;

/// <summary>
/// Endpoint metadata (Plan 5 Task 6): an operator holding a live impersonation session (<see cref="ImpersonationSessions"/>) may call this
/// endpoint with a method other than GET/HEAD while impersonating. Every other endpoint stays read-only under impersonation, session or not.
/// Checked twice, independently: by <see cref="TenantResolutionMiddleware"/> (after routing, on the matched endpoint) and by
/// <see cref="ImpersonationWriteGuard"/> on the request's <c>PlatformDbContext</c>. Mark only endpoints whose writes a dealer could make
/// for themselves and that read no provider secret; never a group that may later gain other endpoints. A marked endpoint must write only
/// through the request-scoped <c>PlatformDbContext</c> (or a sibling of it, <c>CreateSibling</c>), which carries the request info that
/// attributes every audit row to the operator and the session. The <c>Func&lt;Guid, PlatformDbContext&gt;</c> factory's contexts carry no
/// request info and refuse every write while the request impersonates (<see cref="ImpersonationWriteGuard.ForDetachedContexts"/>); never
/// build another context to write from a marked endpoint.
/// </summary>
public sealed class ImpersonatedWriteMetadata
{
    public static readonly ImpersonatedWriteMetadata Instance = new();

    private ImpersonatedWriteMetadata()
    {
    }
}

public static class ImpersonatedWriteExtensions
{
    /// <summary>Marks the endpoint as writable under an impersonation session (<see cref="ImpersonatedWriteMetadata"/>).</summary>
    public static TBuilder AllowImpersonatedWrite<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(ImpersonatedWriteMetadata.Instance);
}
