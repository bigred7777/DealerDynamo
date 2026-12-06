using System.Globalization;
using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Contacts;

/// <summary>A customer's sensitive record as submitted (raw strings; <see cref="SensitiveDataService.Validate"/> checks and normalises).</summary>
public sealed record SensitiveDataInput(string? Ssn, string? DateOfBirth, string? DriverLicenseNumber, string? DriverLicenseState, string? DriverLicenseExpiry);

/// <summary>
/// Validated, normalised values: <see cref="Ssn"/> is 9 ASCII digits, <see cref="DriverLicenseNumber"/> trimmed upper case,
/// <see cref="DriverLicenseState"/> an upper-case USPS code. Null means "not stored".
/// </summary>
public sealed record SensitiveValues(string? Ssn, DateOnly? DateOfBirth, string? DriverLicenseNumber, string? DriverLicenseState, DateOnly? DriverLicenseExpiry);

/// <summary>The JSON property names of the sensitive record, which are also the names in <see cref="SensitiveChanges.Present"/>.</summary>
public static class SensitiveFields
{
    public const string Ssn = "ssn";
    public const string DateOfBirth = "dateOfBirth";
    public const string DriverLicenseNumber = "driverLicenseNumber";
    public const string DriverLicenseState = "driverLicenseState";
    public const string DriverLicenseExpiry = "driverLicenseExpiry";

    public static IReadOnlySet<string> All { get; } =
        new HashSet<string>(StringComparer.Ordinal) { Ssn, DateOfBirth, DriverLicenseNumber, DriverLicenseState, DriverLicenseExpiry };
}

/// <summary>
/// A merge update (ruling R17): the fields named in <paramref name="Present"/> take their value from <paramref name="Values"/>
/// (null clears); every other field keeps what is stored.
/// </summary>
public sealed record SensitiveChanges(SensitiveValues Values, IReadOnlySet<string> Present);

/// <summary>Field errors (keys are the JSON property names; messages never contain the value), or the values when there are none.</summary>
public sealed record SensitiveValidation(IReadOnlyDictionary<string, string> Errors, SensitiveValues? Values);

/// <summary>A decrypted sensitive record, with the row's version for If-Match (null when nothing is stored).</summary>
public sealed record SensitiveRecord(SensitiveValues Values, string? SsnLast4, byte[]? RowVersion);

public enum SensitiveSaveStatus
{
    Saved,
    CustomerNotFound,

    /// <summary>The row exists and no If-Match was sent (428).</summary>
    PreconditionRequired,

    /// <summary>If-Match does not name the current row version, or names one when there is no row (412).</summary>
    Stale,

    /// <summary>A kept field that had to be re-encrypted failed to decrypt (tampered or copied). Nothing was saved.</summary>
    Undecryptable,
}

public sealed record SensitiveSaveResult(SensitiveSaveStatus Status, byte[]? RowVersion = null);

public enum SensitiveReadStatus
{
    Read,
    CustomerNotFound,

    /// <summary>A stored value failed authentication (tampered, or copied from another row, column or tenant). Nothing was returned or audited.</summary>
    Undecryptable,
}

public sealed record SensitiveReadResult(SensitiveReadStatus Status, SensitiveRecord? Record = null);

/// <summary>
/// Stores and reads <c>crm.CustomerSensitive</c> (1:1 with a customer). SSN, date of birth and driver's licence number are
/// encrypted with <see cref="IFieldEncryptor"/>, each bound to the tenant, its column (purpose) and the row id
/// <c>CustomerId</c>, so ciphertext copied onto another customer's row does not decrypt. Writes merge (absent keeps, null clears;
/// see <see cref="SaveAsync"/>) and keep every ciphertext of the row under its one <c>EncryptionKeyId</c>. The SSN's last four
/// digits, the licence state and expiry are stored in clear. Every successful read writes a request-level <c>Read:Record</c> audit
/// row, plus one <c>Read:{field}</c> row per decrypted field through <see cref="SensitiveFieldReader"/>, all before anything is
/// returned. Nothing here logs a value, a last four or a ciphertext.
/// </summary>
public sealed partial class SensitiveDataService(IFieldEncryptor encryptor, SensitiveFieldReader reader, TimeProvider time, ILogger<SensitiveDataService> logger)
{
    public const int MinAge = 16;
    public const int MaxAge = 120;
    public const int LicenseNumberMaxLength = 25;

    /// <summary>The request-level read audit is <c>Read:Record</c>.</summary>
    public const string RecordField = "Record";

    /// <summary>
    /// The USPS codes accepted as a driver's licence state: the 50 states, the District of Columbia and the five inhabited
    /// territories that issue licences (PR, GU, VI, AS, MP). Military mail codes (AA, AE, AP) and the freely associated states
    /// (FM, MH, PW) are not US licensing jurisdictions and are refused.
    /// </summary>
    public static IReadOnlySet<string> UsStateCodes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "FL", "GA", "HI", "ID", "IL", "IN", "IA", "KS", "KY", "LA", "ME", "MD",
        "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC", "ND", "OH", "OK", "OR", "PA", "RI", "SC",
        "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY",
        "DC",
        "PR", "GU", "VI", "AS", "MP",
    };

    /// <summary>
    /// Checks and normalises a record. A null or blank field means "not stored". SSN: 9 ASCII digits, bare or as NNN-NN-NNNN; area
    /// not 000, 666 or 900-999, group not 00, serial not 0000. Dates are ISO <c>yyyy-MM-dd</c>. Date of birth: not after
    /// <paramref name="today"/>, age <see cref="MinAge"/> to <see cref="MaxAge"/> in completed years. Licence number: letters, digits,
    /// spaces and hyphens, at most <see cref="LicenseNumberMaxLength"/>. State: one of <see cref="UsStateCodes"/>, any case.
    /// </summary>
    public static SensitiveValidation Validate(SensitiveDataInput input, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);

        string? ssn = null;
        if (Clean(input.Ssn) is { } rawSsn)
        {
            ssn = NormalizeSsn(rawSsn);
            if (ssn is null)
                errors["ssn"] = "Must be a valid 9-digit Social Security number (area not 000, 666 or 900-999; group not 00; serial not 0000).";
        }

        DateOnly? dob = null;
        if (Clean(input.DateOfBirth) is { } rawDob)
        {
            if (!TryParseDate(rawDob, out var d))
                errors["dateOfBirth"] = "Must be a date (yyyy-MM-dd).";
            else if (d > today)
                errors["dateOfBirth"] = "Must not be in the future.";
            else if (Age(d, today) is < MinAge or > MaxAge)
                errors["dateOfBirth"] = $"Must give an age from {MinAge} to {MaxAge}.";
            else
                dob = d;
        }

        string? license = null;
        if (Clean(input.DriverLicenseNumber) is { } rawLicense)
        {
            license = rawLicense.ToUpperInvariant();
            if (license.Length > LicenseNumberMaxLength || !license.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-'))
            {
                errors["driverLicenseNumber"] = $"Letters, digits, spaces and hyphens only, at most {LicenseNumberMaxLength} characters.";
                license = null;
            }
        }

        string? state = null;
        if (Clean(input.DriverLicenseState) is { } rawState)
        {
            state = rawState.ToUpperInvariant();
            if (!UsStateCodes.Contains(state))
            {
                errors["driverLicenseState"] = "Must be a 2-letter USPS state, district or territory code.";
                state = null;
            }
        }

        DateOnly? expiry = null;
        if (Clean(input.DriverLicenseExpiry) is { } rawExpiry)
        {
            if (TryParseDate(rawExpiry, out var e))
                expiry = e;
            else
                errors["driverLicenseExpiry"] = "Must be a date (yyyy-MM-dd).";
        }

        return errors.Count > 0
            ? new SensitiveValidation(errors, null)
            : new SensitiveValidation(errors, new SensitiveValues(ssn, dob, license, state, expiry));
    }

    /// <summary>Today in UTC, the reference day for the age check.</summary>
    public DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>
    /// Merges <paramref name="changes"/> into the customer's sensitive record and saves (ruling R17): a field named in
    /// <see cref="SensitiveChanges.Present"/> is set to its value (null clears it); any other field keeps what is stored.
    /// <para>
    /// Keys: the row has one <c>EncryptionKeyId</c>. New values are encrypted under the tenant's active key; when that is the row's
    /// key, kept ciphertexts stay as they are. When it is not (a rotation since the last write) and encrypted fields are kept, those
    /// are decrypted here and re-encrypted with the new values in one <see cref="IFieldEncryptor.EncryptManyAsync"/> lease, so every
    /// ciphertext ends under the one key the row names. That internal decrypt is audited as <c>Reencrypt</c> on the row (values are
    /// never returned). A change to plain columns only encrypts nothing and leaves the key as it is.
    /// </para>
    /// <para>
    /// Concurrency: with no row yet, <paramref name="ifMatch"/> must be null (a version cannot match a row that does not exist; a
    /// concurrent first write that loses the unique index is <see cref="SensitiveSaveStatus.Stale"/>); with a row, it must equal the
    /// row's RowVersion. The audit row and the save share one transaction.
    /// </para>
    /// </summary>
    public async Task<SensitiveSaveResult> SaveAsync(PlatformDbContext db, Guid customerId, SensitiveChanges changes, byte[]? ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(changes);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Storing sensitive data needs a tenant context.");
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == customerId, ct))
            return new SensitiveSaveResult(SensitiveSaveStatus.CustomerNotFound);

        var row = await db.Set<CustomerSensitive>().SingleOrDefaultAsync(s => s.CustomerId == customerId, ct);
        var isNew = row is null;
        if (row is null)
        {
            if (ifMatch is not null)
                return new SensitiveSaveResult(SensitiveSaveStatus.Stale);
            row = new CustomerSensitive { TenantId = tenantId, CustomerId = customerId };
        }
        else
        {
            if (ifMatch is null)
                return new SensitiveSaveResult(SensitiveSaveStatus.PreconditionRequired);
            if (!row.RowVersion.AsSpan().SequenceEqual(ifMatch))
                return new SensitiveSaveResult(SensitiveSaveStatus.Stale);
            // The database re-checks the version: a write between our read and this save fails here, not silently.
            db.Entry(row).Property(s => s.RowVersion).OriginalValue = ifMatch;
        }

        var values = changes.Values;
        var encrypted = new[]
        {
            new EncryptedField(SensitiveFields.Ssn, Purposes.CustomerSsn, values.Ssn,
                () => row.SsnEncrypted, b => row.SsnEncrypted = b),
            new EncryptedField(SensitiveFields.DateOfBirth, Purposes.CustomerDateOfBirth,
                values.DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), () => row.DateOfBirthEncrypted, b => row.DateOfBirthEncrypted = b),
            new EncryptedField(SensitiveFields.DriverLicenseNumber, Purposes.CustomerDriverLicenseNumber, values.DriverLicenseNumber,
                () => row.DriverLicenseNumberEncrypted, b => row.DriverLicenseNumberEncrypted = b),
        };
        var replaced = encrypted.Where(f => changes.Present.Contains(f.Name) && f.NewValue is not null).ToList();
        var kept = encrypted.Where(f => !changes.Present.Contains(f.Name) && f.Get() is not null).ToList();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (replaced.Count > 0)
        {
            // Row id = CustomerId: the value is bound to this customer, not to whichever row happens to hold it.
            var batch = await encryptor.EncryptManyAsync(tenantId, customerId, [.. replaced.Select(f => new FieldPlaintext(f.Purpose, f.NewValue!))], ct);
            if (kept.Count > 0 && batch.KeyId != row.EncryptionKeyId)
            {
                List<string> plaintexts;
                try
                {
                    plaintexts = [];
                    foreach (var f in kept)
                        plaintexts.Add(await encryptor.DecryptAsync(tenantId, f.Purpose, customerId, new EncryptedValue(f.Get()!, row.EncryptionKeyId), ct));
                }
                catch (CryptographicException e)
                {
                    LogUndecryptable(logger, customerId, e.GetType().Name);
                    db.ChangeTracker.Clear();
                    return new SensitiveSaveResult(SensitiveSaveStatus.Undecryptable);
                }

                await db.AuditActionAsync(nameof(CustomerSensitive), row.Id, ReencryptAction, null, ct);
                var all = replaced.Concat(kept).ToList();
                var fields = replaced.Select(f => new FieldPlaintext(f.Purpose, f.NewValue!)).Concat(kept.Select((f, i) => new FieldPlaintext(f.Purpose, plaintexts[i]))).ToList();
                batch = await encryptor.EncryptManyAsync(tenantId, customerId, fields, ct);
                for (var i = 0; i < all.Count; i++)
                    all[i].Set(batch.Ciphertexts[i]);
            }
            else
            {
                for (var i = 0; i < replaced.Count; i++)
                    replaced[i].Set(batch.Ciphertexts[i]);
            }

            row.EncryptionKeyId = batch.KeyId;
        }

        foreach (var f in encrypted.Where(f => changes.Present.Contains(f.Name) && f.NewValue is null))
            f.Set(null);
        if (encrypted.All(f => f.Get() is null))
            row.EncryptionKeyId = "";

        if (changes.Present.Contains(SensitiveFields.Ssn))
            row.SsnLast4 = values.Ssn?[5..];
        if (changes.Present.Contains(SensitiveFields.DriverLicenseState))
            row.DriverLicenseState = values.DriverLicenseState;
        if (changes.Present.Contains(SensitiveFields.DriverLicenseExpiry))
            row.DriverLicenseExpiry = values.DriverLicenseExpiry;
        if (isNew)
            db.Add(row);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return new SensitiveSaveResult(SensitiveSaveStatus.Stale);
        }
        catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
        {
            // Another first write for this customer won the (TenantId, CustomerId) unique index.
            db.ChangeTracker.Clear();
            return new SensitiveSaveResult(SensitiveSaveStatus.Stale);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);
        return new SensitiveSaveResult(SensitiveSaveStatus.Saved, row.RowVersion);
    }

    /// <summary>Audit action of the internal decrypt that re-encrypts kept fields under the active key.</summary>
    public const string ReencryptAction = "Reencrypt";

    private sealed record EncryptedField(string Name, string Purpose, string? NewValue, Func<byte[]?> Get, Action<byte[]?> Set);

    /// <summary>
    /// Decrypts the customer's record through <see cref="SensitiveFieldReader"/> (one audit row per decrypted field), then writes
    /// the request-level <c>Read:Record</c> row (on the <c>CustomerSensitive</c> row, or on the <c>Customer</c> when there is none),
    /// all before anything is returned. A customer with nothing stored reads as all nulls. Any field that fails to decrypt makes the whole
    /// read <see cref="SensitiveReadStatus.Undecryptable"/>; it is logged with the customer id only.
    /// </summary>
    public async Task<SensitiveReadResult> ReadAsync(PlatformDbContext db, Guid customerId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == customerId, ct))
            return new SensitiveReadResult(SensitiveReadStatus.CustomerNotFound);

        var row = await db.Set<CustomerSensitive>().AsNoTracking().SingleOrDefaultAsync(s => s.CustomerId == customerId, ct);
        if (row is null)
        {
            // Ruling R18: even an empty answer is a sensitive read; with no row it is recorded on the customer.
            await db.AuditReadAsync(nameof(Customer), customerId, RecordField, ct);
            return new SensitiveReadResult(SensitiveReadStatus.Read, new SensitiveRecord(new SensitiveValues(null, null, null, null, null), null, null));
        }

        try
        {
            var ssn = await DecryptAsync(db, row, Purposes.CustomerSsn, row.SsnEncrypted, ct);
            var dob = await DecryptAsync(db, row, Purposes.CustomerDateOfBirth, row.DateOfBirthEncrypted, ct);
            var license = await DecryptAsync(db, row, Purposes.CustomerDriverLicenseNumber, row.DriverLicenseNumberEncrypted, ct);
            DateOnly? dateOfBirth = dob is null ? null : DateOnly.ParseExact(dob, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            // Ruling R18: one request-level row for every successful read (the plain columns and last four are returned too).
            await db.AuditReadAsync(nameof(CustomerSensitive), row.Id, RecordField, ct);
            return new SensitiveReadResult(SensitiveReadStatus.Read, new SensitiveRecord(
                new SensitiveValues(ssn, dateOfBirth, license, row.DriverLicenseState, row.DriverLicenseExpiry), row.SsnLast4, row.RowVersion));
        }
        catch (CryptographicException e)
        {
            LogUndecryptable(logger, customerId, e.GetType().Name);
            return new SensitiveReadResult(SensitiveReadStatus.Undecryptable);
        }
    }

    private async Task<string?> DecryptAsync(PlatformDbContext db, CustomerSensitive row, string purpose, byte[]? ciphertext, CancellationToken ct) =>
        ciphertext is null
            ? null
            : await reader.ReadAsync(db, nameof(CustomerSensitive), row.Id, purpose, row.CustomerId, new EncryptedValue(ciphertext, row.EncryptionKeyId), ct);

    // The exception's type only: its message and stack carry no value, but nothing about the ciphertext belongs in a log.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Sensitive data for customer {CustomerId} could not be decrypted ({Error}); nothing was returned.")]
    private static partial void LogUndecryptable(ILogger logger, Guid customerId, string error);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static int Age(DateOnly birth, DateOnly today)
    {
        var age = today.Year - birth.Year;
        if (today < birth.AddYears(age))
            age--;
        return age;
    }

    /// <summary>9 ASCII digits (bare or NNN-NN-NNNN) passing the SSA's never-issued rules, as bare digits; otherwise null.</summary>
    private static string? NormalizeSsn(string value)
    {
        string digits;
        if (value.Length == 9)
            digits = value;
        else if (value.Length == 11 && value[3] == '-' && value[6] == '-')
            digits = string.Concat(value.AsSpan(0, 3), value.AsSpan(4, 2), value.AsSpan(7, 4));
        else
            return null;
        if (!digits.All(char.IsAsciiDigit))
            return null;

        var area = int.Parse(digits.AsSpan(0, 3), CultureInfo.InvariantCulture);
        if (area is 0 or 666 or >= 900)
            return null;
        if (digits.AsSpan(3, 2) is "00" || digits.AsSpan(5, 4) is "0000")
            return null;
        return digits;
    }
}
