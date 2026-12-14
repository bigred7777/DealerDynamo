using System.Text.Json;
using System.Text.Json.Serialization;

namespace DealerPlatform.Data.Auditing;

/// <summary>What audit JSON may contain. Ciphertext and its key id never appear; bookkeeping columns are noise.</summary>
public static class AuditSettings
{
    public const string Insert = "Insert";
    public const string Update = "Update";
    public const string Delete = "Delete";
    public const string SoftDelete = "SoftDelete";
    public const string ReadPrefix = "Read:";

    /// <summary>An operator request made as the tenant (written before the request runs).</summary>
    public const string Impersonate = "Impersonate";

    /// <summary>The actor tier of every audit row written under an impersonation session (Plan 5 Task 6).</summary>
    public const string ImpersonationTier = "Operator";

    /// <summary>Prefix of operator console actions ("Ops:{operation}").</summary>
    public const string OpsPrefix = "Ops:";

    /// <summary>Width of platform.AuditLog.Action.</summary>
    public const int MaxActionLength = 32;

    private static readonly HashSet<string> ExcludedNames = ["EncryptionKeyId", "RowVersion", "UpdatedAt", "UpdatedBy"];

    /// <summary>
    /// Properties whose values never reach the audit trail, not even in clear for search columns: Before/After carry only a marker
    /// (<see cref="SetMarker"/>, <see cref="ChangedMarker"/>, <see cref="ClearedMarker"/>), so the trail still shows that it changed.
    /// Redacted on every entity, by name.
    /// </summary>
    private static readonly HashSet<string> RedactedNames = ["SsnLast4"];

    /// <summary>
    /// People data encryption (Task 2, spec E7): a dealership person's address, name and sign-in subject are redacted on
    /// <see cref="Platform.User"/> only. Other entities with a property of the same name (a vendor's or a probe's <c>Email</c>) keep
    /// their values: the rule is keyed by entity type, not by name.
    /// </summary>
    private static readonly HashSet<string> RedactedPersonProperties =
        [nameof(Platform.User.Email), nameof(Platform.User.DisplayName), nameof(Platform.User.IdentityProviderSubject)];

    public const string SetMarker = "<set>";
    public const string ChangedMarker = "<changed>";
    public const string ClearedMarker = "<cleared>";

    /// <summary>Whether <paramref name="propertyName"/> of <paramref name="entityType"/> is written to audit JSON as a marker only.</summary>
    public static bool IsRedacted(Type entityType, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(propertyName);
        return RedactedNames.Contains(propertyName)
               || (typeof(Platform.User).IsAssignableFrom(entityType) && RedactedPersonProperties.Contains(propertyName));
    }

    /// <summary>The value-free marker for a redacted property: null to value is set, value to null cleared, value to another value changed; null when there is nothing to say.</summary>
    public static string? Marker(object? original, object? current) => (original, current) switch
    {
        (null, null) => null,
        (null, _) => SetMarker,
        (_, null) => ClearedMarker,
        _ => ChangedMarker,
    };

    public static bool IsExcluded(string name, Type clrType) =>
        clrType == typeof(byte[]) || name.EndsWith("Encrypted", StringComparison.Ordinal) || ExcludedNames.Contains(name);

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.General) { Converters = { new JsonStringEnumConverter() } };
}
