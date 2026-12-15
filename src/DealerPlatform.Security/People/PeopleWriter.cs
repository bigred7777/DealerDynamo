using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace DealerPlatform.Security.People;

/// <summary>
/// The one writer of a dealership person's encrypted name and address (people data encryption, spec E1 and E2): both fields under the
/// dealership's active data key in one <see cref="IFieldEncryptor.EncryptManyAsync"/> call (so the row keeps one key id), bound to the
/// dealership, the column (<see cref="Purposes.PersonEmail"/>, <see cref="Purposes.PersonDisplayName"/>) and the person's <c>User.Id</c>,
/// plus the address's fingerprint (<see cref="PeopleFingerprints"/>). While the plain <c>Email</c> and <c>DisplayName</c> columns exist they
/// are kept in step. Register as a singleton.
/// </summary>
public sealed class PeopleWriter(IFieldEncryptor encryptor, PeopleFingerprints fingerprints, PeopleDirectory directory)
{
    // EF Core's generator for Guid keys on SQL Server (what a new User got until now): ids that sort in insert order under the
    // clustered (TenantId, Id) key.
    private static readonly SequentialGuidValueGenerator Ids = new();

    /// <summary>The encrypted values and fingerprint of a person, for a caller that hands them to a procedure (<c>usp_CreateTenantV2</c>).</summary>
    /// <exception cref="ArgumentException">The address has no fingerprint (see <see cref="PeopleFingerprints.Normalize"/>).</exception>
    public async Task<EncryptedPerson> EncryptAsync(Guid tenantId, Guid userId, string email, string displayName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(displayName);
        // The fingerprint first: an address without one is refused before anything is encrypted.
        var fingerprint = await fingerprints.OfAsync(tenantId, email, ct);
        var batch = await encryptor.EncryptManyAsync(tenantId, userId,
            [new FieldPlaintext(Purposes.PersonEmail, email), new FieldPlaintext(Purposes.PersonDisplayName, displayName)], ct);
        return new EncryptedPerson(batch.Ciphertexts[0], batch.Ciphertexts[1], batch.KeyId, fingerprint);
    }

    /// <summary>
    /// A new, untracked person of the dealership with a new id and every people column set: the plain address and name, both encrypted,
    /// the key id and the fingerprint. The caller adds and saves it.
    /// </summary>
    public async Task<User> NewAsync(Guid tenantId, string email, string displayName, UserStatus status, CancellationToken ct)
    {
        var id = NewId();
        var encrypted = await EncryptAsync(tenantId, id, email, displayName, ct);
        return Build(tenantId, id, email, displayName, status, encrypted);
    }

    /// <summary>A new person id, in the order EF Core's SQL Server generator gives them (what <see cref="NewAsync"/> uses).</summary>
    public static Guid NewId() => Ids.Next(null!);

    /// <summary>
    /// A new, untracked person built from values <see cref="EncryptAsync"/> produced for <paramref name="userId"/>, for a caller that encrypts
    /// once and then inserts on each attempt of a write that may run again (a People write retried after a deadlock): every attempt gets a
    /// fresh entity with the same id and the same ciphertext. The caller adds and saves it.
    /// </summary>
    public static User Build(Guid tenantId, Guid userId, string email, string displayName, UserStatus status, EncryptedPerson encrypted)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(encrypted);
        return new User
        {
            Id = userId,
            TenantId = tenantId,
            Email = email,
            DisplayName = displayName,
            Status = status,
            EmailEncrypted = encrypted.EmailEncrypted,
            DisplayNameEncrypted = encrypted.DisplayNameEncrypted,
            EncryptionKeyId = encrypted.EncryptionKeyId,
            EmailFingerprint = encrypted.EmailFingerprint,
        };
    }

    /// <summary>
    /// Renames <paramref name="person"/> (tracked by <paramref name="db"/>); the caller saves, inside its own transaction. The same name
    /// (ordinal) encrypts nothing again; it only brings a drifted plain name back in step. A person not converted yet (no <c>EmailEncrypted</c>) gets only the plain name: the migrator's backfill
    /// converts such rows, so a rename never computes a fingerprint that could collide. A converted person has both fields encrypted again
    /// in one call (one key id, the active one, even after a rotation) and the plain name kept in step. The current address is decrypted
    /// for that: a <see cref="CryptographicException"/> (it does not decrypt) propagates and nothing is changed.
    /// </summary>
    /// <returns>Whether the person's name changed (false when the stored name already was <paramref name="displayName"/>, even if a drifted
    /// plain name was brought back in step): the caller audits a rename only then.</returns>
    public async Task<bool> RenameAsync(PlatformDbContext db, User person, string displayName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(person);
        ArgumentNullException.ThrowIfNull(displayName);
        if (db.Tenant.TenantId != person.TenantId)
            throw new ArgumentException("The person is not of the context's dealership.", nameof(person));

        if (person.EmailEncrypted is null)
        {
            var renamed = !string.Equals(person.DisplayName, displayName, StringComparison.Ordinal);
            if (renamed)
                person.DisplayName = displayName;
            directory.Forget(db, person.Id);
            return renamed;
        }

        if (string.IsNullOrEmpty(person.EncryptionKeyId))
            throw new CryptographicException("The value could not be decrypted.");
        if (person.DisplayNameEncrypted is not null && await CurrentNameAsync(person, ct) is { } current
            && string.Equals(current, displayName, StringComparison.Ordinal))
        {
            // The stored name is already this one. A plain name that drifted from it (a write by a build that knows only the plain column)
            // is brought back in step; nothing is encrypted again.
            if (!string.Equals(person.DisplayName, displayName, StringComparison.Ordinal))
            {
                person.DisplayName = displayName;
                directory.Forget(db, person.Id);
            }
            return false;
        }

        var email = await encryptor.DecryptAsync(person.TenantId, Purposes.PersonEmail, person.Id,
            new EncryptedValue(person.EmailEncrypted, person.EncryptionKeyId), ct);
        var batch = await encryptor.EncryptManyAsync(person.TenantId, person.Id,
            [new FieldPlaintext(Purposes.PersonEmail, email), new FieldPlaintext(Purposes.PersonDisplayName, displayName)], ct);
        person.EmailEncrypted = batch.Ciphertexts[0];
        person.DisplayNameEncrypted = batch.Ciphertexts[1];
        person.EncryptionKeyId = batch.KeyId;
        // The plain name is kept in step while the column exists. A build that knows only the plain column (G0, after a revert) would let
        // the two drift on a rename; Task 6's verify re-encrypts converted rows whose decrypted name differs from the plain one.
        person.DisplayName = displayName;
        directory.Forget(db, person.Id);
        return true;
    }

    /// <summary>The stored name, or null when it does not decrypt (a rename then writes a fresh one).</summary>
    private async Task<string?> CurrentNameAsync(User person, CancellationToken ct)
    {
        try
        {
            return await encryptor.DecryptAsync(person.TenantId, Purposes.PersonDisplayName, person.Id,
                new EncryptedValue(person.DisplayNameEncrypted!, person.EncryptionKeyId!), ct);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
