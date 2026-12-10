namespace DealerPlatform.Settings;

/// <summary>Where a setting's value may live: the tenant row only, a rooftop row only, or either (rooftop row first, then tenant).</summary>
public enum SettingScope
{
    Tenant,
    Rooftop,
    Both,
}

/// <summary>
/// The lowest tier that may change a setting. Ordered: a higher tier may change what a lower tier may (an operator may change a dealer
/// setting; nothing outside the platform's own code writes a System setting).
/// </summary>
public enum EditableBy
{
    Dealer,
    Operator,
    System,
}

public enum SettingType
{
    String,
    Int,
    Bool,
    TimeOfDay,
    Enum,
    Email,
    PostalAddress,
}

/// <summary>
/// One configurable property (spec 7.5). <see cref="Validate"/> runs after the type check, on the normalised value, and returns an
/// error message or null. An <see cref="SettingType.Enum"/> setting lists its <see cref="EnumValues"/>. There is deliberately no
/// <c>IsSecret</c> flag: secrets live only in connection tables, and <see cref="SettingsCatalog"/> refuses secret-like keys.
/// </summary>
public sealed record SettingDefinition(
    string Key,
    SettingType Type,
    string? Default,
    SettingScope Scope,
    EditableBy EditableBy,
    Func<string, EffectiveContext, string?>? Validate = null,
    IReadOnlyList<string>? EnumValues = null);

/// <summary>
/// What a validator may consult. <see cref="Entitlement"/> reads the effective entitlement value for a key now (rooftop row, tenant row,
/// catalog default; null for a key not in <c>EntitlementCatalog</c>). <see cref="Effective"/> reads another setting's effective value at the level being written (rooftop row, tenant
/// row, default, as stored before this write), for checks that span keys such as a non-empty quiet-hours window; null means the catalog default is unset.
/// </summary>
public sealed record EffectiveContext(Guid TenantId, Guid? RooftopId, Func<string, string?> Entitlement, Func<string, string?>? Effective = null);

/// <summary>
/// A setting's effective value for a tenant (and rooftop). <see cref="Source"/>: <c>default</c>, <c>tenant</c>, <c>rooftop</c> or
/// <c>entitlement-clamped</c> (an entitlement turned the value off; see <c>EffectiveSettings</c>). <see cref="EditableByCaller"/>: whether the caller's tier may change it and the key can be
/// set at the level asked for (scope).
/// </summary>
public sealed record EffectiveSetting(string Key, string? Value, string Source, bool EditableByCaller);

/// <summary>Source names of <see cref="EffectiveSetting.Source"/>.</summary>
public static class SettingSources
{
    public const string Default = "default";
    public const string Tenant = "tenant";
    public const string Rooftop = "rooftop";
    public const string EntitlementClamped = "entitlement-clamped";
}

/// <summary>The outcome of <see cref="SettingsService.SetAsync(Data.PlatformDbContext, Guid, Guid?, string, string, EditableBy, string?, CancellationToken)"/>.</summary>
public abstract record SettingWriteResult
{
    private SettingWriteResult() { }

    /// <summary>Saved. <paramref name="Created"/> when the row did not exist before; <paramref name="RowVersion"/> is the new version (the ETag).</summary>
    public sealed record Ok(Guid SettingId, byte[] RowVersion, bool Created) : SettingWriteResult;

    /// <summary>The key is not in the catalog.</summary>
    public sealed record UnknownKey : SettingWriteResult;

    /// <summary>The actor's tier is below the definition's <see cref="SettingDefinition.EditableBy"/>.</summary>
    public sealed record NotEditable : SettingWriteResult;

    /// <summary>A rooftop was given for a Tenant-scope key, or none for a Rooftop-scope key.</summary>
    public sealed record WrongScope : SettingWriteResult;

    /// <summary>The value fails the type check or the validator. <paramref name="Message"/> names no secret and no personal data.</summary>
    public sealed record Invalid(string Message) : SettingWriteResult;

    /// <summary>The reason is not acceptable (too long). <paramref name="Message"/> is reported against the reason, not the value.</summary>
    public sealed record InvalidReason(string Message) : SettingWriteResult;

    /// <summary>An operator write without a reason.</summary>
    public sealed record ReasonRequired : SettingWriteResult;

    /// <summary>The rooftop does not exist in the tenant.</summary>
    public sealed record RooftopNotFound : SettingWriteResult;

    /// <summary>A store's value was removed (<see cref="SettingsService.ClearAsync"/>); the store follows the group value or the default again.</summary>
    public sealed record Cleared(Guid SettingId) : SettingWriteResult;

    /// <summary>A clear found no store row for the key (HTTP 404).</summary>
    public sealed record NotFound : SettingWriteResult;

    /// <summary>The row exists and the caller asked for a checked write without sending its version (HTTP 428).</summary>
    public sealed record PreconditionRequired : SettingWriteResult;

    /// <summary>The caller's version is not the row's (or the row appeared or changed meanwhile) (HTTP 412).</summary>
    public sealed record PreconditionFailed : SettingWriteResult;
}

/// <summary>
/// Optimistic concurrency for a checked write: <see cref="IfMatch"/> is the row version the caller last read (null when it has none).
/// A missing row may be created without one; an existing row needs it and it must match.
/// </summary>
public sealed record SettingPrecondition(byte[]? IfMatch);
