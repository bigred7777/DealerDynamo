using DealerPlatform.Data;
using DealerPlatform.Data.Interceptors;

namespace DealerPlatform.Security.Encryption;

/// <summary>
/// The only route for application code to read a sensitive field in plaintext. Writes the read audit row (via the context, so it
/// joins the context's current transaction) BEFORE returning: if the audit fails the plaintext is never handed out (fail closed).
/// </summary>
public sealed class SensitiveFieldReader(IFieldEncryptor encryptor)
{
    public async Task<string> ReadAsync(PlatformDbContext db, string entityType, Guid entityId, string purpose, EncryptedValue value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Reading a sensitive field needs a tenant context.");
        var plaintext = await encryptor.DecryptAsync(tenantId, purpose, value, ct);
        await db.AuditReadAsync(entityType, entityId, Purposes.FieldName(purpose), ct);
        return plaintext;
    }
}
