using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Messaging.Consumers;

/// <summary>
/// Tenant and correlation of the message being handled. Register as SCOPED (never singleton or static): the consumer
/// host creates one DI scope per message and calls <see cref="Set"/> exactly once, before anything resolves a DbContext.
/// </summary>
public sealed class MessageTenantContext : ITenantContext, ICorrelationContext
{
    private Guid? _tenantId;
    private Guid _correlationId;

    public Guid? TenantId => _tenantId;
    public Guid? UserId => null;
    public Guid CorrelationId => _correlationId;

    public void Set(Guid tenantId, Guid correlationId)
    {
        if (_tenantId is not null)
            throw new InvalidOperationException("The message tenant context is set once per message scope.");
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId must not be empty.", nameof(tenantId));
        _tenantId = tenantId;
        _correlationId = correlationId;
    }
}
