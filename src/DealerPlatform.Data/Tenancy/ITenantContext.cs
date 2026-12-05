namespace DealerPlatform.Data.Tenancy;

public interface ITenantContext
{
    Guid? TenantId { get; }
    Guid? UserId { get; }
}

/// <summary>No tenant, no user. Used by design-time tooling and the migrator.</summary>
public sealed class NullTenantContext : ITenantContext
{
    public Guid? TenantId => null;
    public Guid? UserId => null;
}
