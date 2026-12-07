namespace DealerPlatform.Settings;

/// <summary>
/// Effective values that combine a dealer setting with a contract entitlement (spec 7.5: "effective value = the dealer setting clamped
/// by the entitlement"), as of the app clock's now. In this task only the channel switches interact with entitlements:
/// <c>sms.enabled</c> is <c>sms.included &amp;&amp; (dealer setting sms.enabled ?? true)</c>, and likewise for email. The clamp itself lives in
/// <see cref="SettingsService.GetEffectiveAsync(Guid, Guid?, EditableBy, CancellationToken)"/> (source <c>entitlement-clamped</c>), so
/// what the senders see and what the settings screens show cannot disagree. Allowances and the other entitlements are enforced by later
/// tasks. Stateless; a singleton.
/// </summary>
public sealed class EffectiveSettings(SettingsService settings)
{
    /// <summary>
    /// Bool settings whose effective value is the setting AND the entitlement: a setting that is on while its entitlement is off reads
    /// <c>false</c> with source <see cref="SettingSources.EntitlementClamped"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BoolClamps { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SettingKeys.SmsEnabled] = EntitlementKeys.SmsIncluded,
        [SettingKeys.EmailEnabled] = EntitlementKeys.EmailIncluded,
    };

    /// <summary>Whether the rooftop may send SMS now: the contract includes SMS and the dealer has not switched it off.</summary>
    public Task<bool> SmsEnabledAsync(Guid tenantId, Guid? rooftopId, CancellationToken ct) => IsTrueAsync(tenantId, rooftopId, SettingKeys.SmsEnabled, ct);

    /// <summary>Whether the rooftop may send email now: the contract includes email and the dealer has not switched it off.</summary>
    public Task<bool> EmailEnabledAsync(Guid tenantId, Guid? rooftopId, CancellationToken ct) => IsTrueAsync(tenantId, rooftopId, SettingKeys.EmailEnabled, ct);

    private async Task<bool> IsTrueAsync(Guid tenantId, Guid? rooftopId, string key, CancellationToken ct) =>
        (await settings.GetEffectiveAsync(tenantId, rooftopId, key, ct)).Value == "true";
}
