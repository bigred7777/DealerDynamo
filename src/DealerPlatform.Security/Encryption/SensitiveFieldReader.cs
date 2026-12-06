using DealerPlatform.Data;
using DealerPlatform.Data.Interceptors;

namespace DealerPlatform.Security.Encryption;

/// <summary>
/// The only route for application code to read a sensitive field in plaintext. Writes the read audit row (via the context, so it
/// joins the context's current transaction) BEFORE returning: if the audit fails the plaintext is never handed out (fail closed).
/// </summary>
public sealed class SensitiveFieldReader(IFieldEncryptor encryptor)
{
    /// <param name="db">The context the audit row is written through (its tenant decrypts).</param>
    /// <param name="entityType">Audited entity type, e.g. <c>CustomerSensitive</c>.</param>
    /// <param name="entityId">Audited entity id: the primary key of the row holding the value.</param>
    /// <param name="purpose">The column's purpose (<see cref="Purposes"/>).</param>
    /// <param name="rowId">The row id the value was encrypted under (see <see cref="IFieldEncryptor"/>); for
    /// <c>crm.CustomerSensitive</c> the CustomerId, which is not the audited <paramref name="entityId"/>.</param>
    /// <param name="value">The stored ciphertext and key id.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string> ReadAsync(PlatformDbContext db, string entityType, Guid entityId, string purpose, Guid rowId, EncryptedValue value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Reading a sensitive field needs a tenant context.");
        var plaintext = await encryptor.DecryptAsync(tenantId, purpose, rowId, value, ct);
        await db.AuditReadAsync(entityType, entityId, Purposes.FieldName(purpose), ct);
        return plaintext;
    }
}
