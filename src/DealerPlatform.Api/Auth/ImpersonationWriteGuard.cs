using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Defence in depth for impersonation. The gate already refuses every method but GET/HEAD while impersonating, except on endpoints marked
/// <see cref="ImpersonatedWriteMetadata"/> under a live session, but the platform login is a member of dp_app and could write: this
/// interceptor, on the request's <c>PlatformDbContext</c>, refuses <c>SaveChanges</c> and every non-query command
/// (<c>ExecuteUpdate</c>/<c>ExecuteDelete</c>/<c>ExecuteSql</c>) while <see cref="RequestTenantContext.IsImpersonating"/>, unless it sees for
/// itself BOTH that the request carries a session (<see cref="RequestTenantContext.ImpersonationSessionId"/>, set only after the session was
/// read from the database) AND that the endpoint being executed carries <see cref="ImpersonatedWriteMetadata"/>. No HTTP context or no
/// endpoint: refused. So a GET endpoint that writes, or any unmarked endpoint, cannot write under impersonation, session or not.
/// <para>
/// Detached contexts (<see cref="ForDetachedContexts"/>: the singleton <c>Func&lt;Guid, PlatformDbContext&gt;</c> factory, which carries no
/// request info, so its audit rows could not be attributed to the operator): every write is refused while the current HTTP request is
/// impersonating, session and marker or not. Outside a request (hosted services) they write normally.
/// </para>
/// The <c>Impersonate</c> audit row is unaffected: <see cref="ImpersonationAudit"/> writes it through its own context.
/// Refusals surface as <see cref="ImpersonationReadOnlyException"/>, answered 403 <c>forbidden</c> by the exception handler.
/// </summary>
public sealed class ImpersonationWriteGuard : ISaveChangesInterceptor, IDbCommandInterceptor
{
    private readonly RequestTenantContext? _request;
    private readonly IHttpContextAccessor _accessor;

    /// <summary>The guard of the request's own context, bound to its <see cref="RequestTenantContext"/>.</summary>
    public ImpersonationWriteGuard(RequestTenantContext request, IHttpContextAccessor accessor)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
    }

    private ImpersonationWriteGuard(IHttpContextAccessor accessor)
    {
        _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
    }

    /// <summary>
    /// The guard of contexts built outside the request scope (no request info): refuses every write while the current HTTP request (if
    /// any) is impersonating. Stateless; one instance may serve every such context.
    /// </summary>
    public static ImpersonationWriteGuard ForDetachedContexts(IHttpContextAccessor accessor) => new(accessor);

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Refuse();
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Refuse();
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Refuse();
        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Refuse();
        return ValueTask.FromResult(result);
    }

    private void Refuse()
    {
        if (_request is null)
        {
            if (_accessor.HttpContext?.RequestServices.GetService<RequestTenantContext>() is { IsImpersonating: true })
                throw new ImpersonationReadOnlyException();
            return;
        }
        if (!_request.IsImpersonating)
            return;
        var marked = _accessor.HttpContext?.GetEndpoint()?.Metadata.GetMetadata<ImpersonatedWriteMetadata>() is not null;
        if (_request.ImpersonationSessionId is null || !marked)
            throw new ImpersonationReadOnlyException();
    }
}

/// <summary>A write was attempted through the request's context while an operator impersonates a tenant (read-only).</summary>
public sealed class ImpersonationReadOnlyException() : InvalidOperationException("Impersonation is read-only: the request's PlatformDbContext refuses writes.");
