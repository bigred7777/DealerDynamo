namespace DealerPlatform.Data.Common;

/// <summary>Base for every table. Audit columns are filled by <see cref="PlatformDbContext"/> on save.</summary>
public abstract class Entity
{
    public Guid Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public Guid? UpdatedBy { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Tenant-owned table. Under RLS; clustered on (TenantId, Id).</summary>
public abstract class TenantEntity : Entity
{
    public Guid TenantId { get; set; }
}

/// <summary>Tenant-owned table scoped to one rooftop.</summary>
public abstract class RooftopEntity : TenantEntity
{
    public Guid RooftopId { get; set; }
}

public interface ISoftDeletable
{
    bool IsDeleted { get; set; }
}
