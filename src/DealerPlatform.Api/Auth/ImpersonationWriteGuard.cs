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
/// The <c>Impersonate</c> audit row is unaffected: <see cref="ImpersonationAudit"/> writes it through its own context.
/// Refusals surface as <see cref="ImpersonationReadOnlyException"/>, answered 403 <c>forbidden</c> by the exception handler.
/// </summary>
public sealed class ImpersonationWriteGuard(RequestTenantContext request, IHttpContextAccessor accessor) : ISaveChangesInterceptor, IDbCommandInterceptor
{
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
        if (!request.IsImpersonating)
            return;
        var marked = accessor.HttpContext?.GetEndpoint()?.Metadata.GetMetadata<ImpersonatedWriteMetadata>() is not null;
        if (request.ImpersonationSessionId is null || !marked)
            throw new ImpersonationReadOnlyException();
    }
}

/// <summary>A write was attempted through the request's context while an operator impersonates a tenant (read-only).</summary>
public sealed class ImpersonationReadOnlyException() : InvalidOperationException("Impersonation is read-only: the request's PlatformDbContext refuses writes.");
