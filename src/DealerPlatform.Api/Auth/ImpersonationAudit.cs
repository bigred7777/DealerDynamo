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
/// or body, which may carry personal data).
/// </summary>
public sealed class ImpersonationAudit(ApiConnectionStrings connections)
{
    public async Task WriteAsync(Guid tenantId, string operatorSubject, string method, string path, IRequestInfo requestInfo, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connections.Platform).Options;
        await using var db = new PlatformDbContext(options, new TargetTenant(tenantId), requestInfo);
        var after = JsonSerializer.Serialize(new { Operator = operatorSubject, Method = method, Path = path }, AuditSettings.Json);
        await db.AuditActionAsync("Tenant", tenantId, AuditSettings.Impersonate, after, ct);
    }

    private sealed record TargetTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
