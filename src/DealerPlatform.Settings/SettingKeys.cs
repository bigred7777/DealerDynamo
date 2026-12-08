namespace DealerPlatform.Settings;

/// <summary>
/// Every <c>platform.TenantSetting</c> key, in one place (Plan 4 Task 3). The Plan 3 keys keep their names (spec 7.5: no renames,
/// no data migration in v1); new keys use the dotted style. The Plan 3 readers' own constants (<c>QuietHoursWindow.StartKey</c>,
/// <c>RooftopClock.SettingKey</c>, ...) point here. Each constant has a <see cref="SettingsCatalog"/> entry.
/// </summary>
public static class SettingKeys
{
    // Plan 3 keys (current names).
    public const string QuietHoursStart = "QuietHoursStart";
    public const string QuietHoursEnd = "QuietHoursEnd";
    public const string PostalAddress = "PostalAddress";
    public const string CampaignAudienceScope = "CampaignAudienceScope";
    public const string AppointmentReminderHours = "AppointmentReminderHours";
    public const string AppointmentReminderTemplateId = "AppointmentReminderTemplateId";
    public const string LeadResponseSlaMinutes = "LeadResponseSlaMinutes";
    public const string TimeZone = "TimeZone";

    // Plan 4 keys.
    public const string EmailSenderDisplayName = "email.senderDisplayName";
    public const string SmsSenderName = "sms.senderName";
    public const string SmsCampaignRatePerMinute = "sms.campaignRatePerMinute";

    /// <summary>The dealer's SMS switch at a rooftop; effective only while <c>sms.included</c> is entitled (Task 4, <see cref="EffectiveSettings"/>).</summary>
    public const string SmsEnabled = "sms.enabled";

    /// <summary>The dealer's email switch at a rooftop; effective only while <c>email.included</c> is entitled.</summary>
    public const string EmailEnabled = "email.enabled";
}
