using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Defence in depth for read-only impersonation. The gate already refuses every method but GET/HEAD while impersonating, but the
/// platform login is a member of dp_app and could write: this interceptor, on the request's <c>PlatformDbContext</c>, refuses
/// <c>SaveChanges</c> and every non-query command (<c>ExecuteUpdate</c>/<c>ExecuteDelete</c>/<c>ExecuteSql</c>) while
/// <see cref="RequestTenantContext.IsImpersonating"/>, so a GET endpoint that writes cannot write under impersonation.
/// The <c>Impersonate</c> audit row is unaffected: <see cref="ImpersonationAudit"/> writes it through its own context.
/// Refusals surface as <see cref="ImpersonationReadOnlyException"/>, answered 403 <c>forbidden</c> by the exception handler.
/// </summary>
public sealed class ImpersonationWriteGuard(RequestTenantContext request) : ISaveChangesInterceptor, IDbCommandInterceptor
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
        if (request.IsImpersonating)
            throw new ImpersonationReadOnlyException();
    }
}

/// <summary>A write was attempted through the request's context while an operator impersonates a tenant (read-only).</summary>
public sealed class ImpersonationReadOnlyException() : InvalidOperationException("Impersonation is read-only: the request's PlatformDbContext refuses writes.");
