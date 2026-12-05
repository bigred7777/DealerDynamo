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

    /// <summary>Prefix of operator console actions ("Ops:{operation}").</summary>
    public const string OpsPrefix = "Ops:";

    /// <summary>Width of platform.AuditLog.Action.</summary>
    public const int MaxActionLength = 32;

    private static readonly HashSet<string> ExcludedNames = ["EncryptionKeyId", "RowVersion", "UpdatedAt", "UpdatedBy"];

    public static bool IsExcluded(string name, Type clrType) =>
        clrType == typeof(byte[]) || name.EndsWith("Encrypted", StringComparison.Ordinal) || ExcludedNames.Contains(name);

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.General) { Converters = { new JsonStringEnumConverter() } };
}
