using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Writes the <c>Impersonate</c> AuditLog row of an impersonated request, in the target tenant, before the request runs. Uses its
/// own context and connection on the platform login (tenant in SESSION_CONTEXT, no user), committed on its own: the row stays even
/// if the request then fails or is refused. AfterJson: the operator's account id, the method and the path (never the query string
/// or body, which may carry personal data); the <c>OperatorSubject</c> column carries the operator's account id too (final review A5).
/// </summary>
public sealed class ImpersonationAudit(ApiConnectionStrings connections)
{
    public async Task WriteAsync(Guid tenantId, string operatorSubject, string method, string path, IRequestInfo requestInfo, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connections.Platform).Options;
        // Final review A5: the row's OperatorSubject column names the operator (queryable by operator), whatever the request info holds yet.
        await using var db = new PlatformDbContext(options, new TargetTenant(tenantId), new OperatorRequestInfo(requestInfo, operatorSubject));
        var after = JsonSerializer.Serialize(new { Operator = operatorSubject, Method = method, Path = path }, AuditSettings.Json);
        await db.AuditActionAsync("Tenant", tenantId, AuditSettings.Impersonate, after, ct);
    }

    /// <summary>The request's info with <see cref="IRequestInfo.OperatorSubject"/> set to the impersonating operator (no session: it is not a write).</summary>
    private sealed class OperatorRequestInfo(IRequestInfo inner, string operatorSubject) : IRequestInfo
    {
        public string? IpAddress => inner.IpAddress;

        public string? OperatorSubject => operatorSubject;
    }

    private sealed record TargetTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
