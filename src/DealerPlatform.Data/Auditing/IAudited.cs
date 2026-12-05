namespace DealerPlatform.Data.Auditing;

/// <summary>Marker: every insert, update, delete and soft delete of the entity writes a platform.AuditLog row in the same SaveChanges.</summary>
public interface IAudited;
