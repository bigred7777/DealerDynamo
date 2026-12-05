using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Identity.PersonalData;

/// <summary>
/// Keys for Identity's personal-data protection, stored in <c>identity.PersonalDataKey</c> protected by ASP.NET Core Data Protection.
/// Loaded lazily on first use (not at construction: the account context's model, which captures the protector, is built before any
/// key is needed) and cached for the life of the process. The first instance to need a key creates key "1"; a concurrent creator
/// loses on the primary key and reads the winner's. Rotation is not supported: the unique NormalizedEmail index holds only while
/// every lookup value is protected under the one key.
/// </summary>
public sealed class PersonalDataKeyRing(IServiceScopeFactory scopes, IDataProtectionProvider dataProtection, TimeProvider time)
    : ILookupProtectorKeyRing
{
    public const string Purpose = "DealerPlatform.Identity.PersonalDataKey.v1";
    public const string InitialKeyId = "1";

    private readonly Lock _gate = new();
    private volatile IReadOnlyDictionary<string, byte[]>? _keys;

    public string CurrentKeyId
    {
        get
        {
            _ = Keys;
            return InitialKeyId;
        }
    }

    /// <summary>Identity's interface returns "the key" as a string; key material never leaves this class, so this returns the key id.</summary>
    public string this[string keyId] => Keys.ContainsKey(keyId) ? keyId : throw new CryptographicException("Unknown personal-data key.");

    public IEnumerable<string> GetAllKeyIds() => Keys.Keys;

    internal byte[] GetKey(string keyId) =>
        Keys.TryGetValue(keyId, out var key) ? key : throw new CryptographicException("Unknown personal-data key.");

    private IReadOnlyDictionary<string, byte[]> Keys => _keys ?? Load();

    private IReadOnlyDictionary<string, byte[]> Load()
    {
        lock (_gate)
        {
            if (_keys is not null)
                return _keys;

            var protector = dataProtection.CreateProtector(Purpose);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var rows = db.PersonalDataKeys.AsNoTracking().ToList();
            if (rows.All(r => r.KeyId != InitialKeyId))
            {
                var material = RandomNumberGenerator.GetBytes(32);
                try
                {
                    db.PersonalDataKeys.Add(new PersonalDataKey
                    {
                        KeyId = InitialKeyId, ProtectedKey = protector.Protect(material), CreatedAt = time.GetUtcNow().UtcDateTime,
                    });
                    db.SaveChanges();
                }
                catch (DbUpdateException)
                {
                    // Another instance created it first; use theirs.
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(material);
                }

                db.ChangeTracker.Clear();
                rows = db.PersonalDataKeys.AsNoTracking().ToList();
            }

            // Not cached: the next call retries (an insert that failed for another reason than a lost race leaves no key).
            if (rows.All(r => r.KeyId != InitialKeyId))
                throw new InvalidOperationException("The personal-data key could not be created or read.");

            var keys = rows.ToDictionary(r => r.KeyId, r => protector.Unprotect(r.ProtectedKey), StringComparer.Ordinal);
            if (keys.Values.Any(k => k.Length != 32))
                throw new CryptographicException("A personal-data key has an invalid length.");
            _keys = keys;
            return keys;
        }
    }
}
