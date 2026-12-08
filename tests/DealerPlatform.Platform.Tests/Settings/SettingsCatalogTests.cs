using System.Reflection;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Settings;

/// <summary>Plan 4 Task 3: the settings catalog (keys, tiers, scopes, validators) and <see cref="SettingsService"/> on a real database.</summary>
[Collection("platform")]
public sealed class SettingsCatalogTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private SettingsService Service => _api.Services.GetRequiredService<SettingsService>();

    /// <summary>Every TenantSetting key the Plan 3 code reads, through the constants the readers use.</summary>
    private static readonly string[] Plan3ReaderKeys =
    [
        QuietHoursWindow.StartKey,
        QuietHoursWindow.EndKey,
        EmailFooter.PostalAddressKey,
        CampaignSendJobHandler.PostalAddressKey,
        AudienceScope.SettingKey,
        AppointmentService.ReminderHoursKey,
        AppointmentReminderJobHandler.TemplateSettingKey,
        LeadProcessor.SlaSettingKey,
        RooftopClock.SettingKey,
    ];

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync()
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(Sql, "Settings " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    private async Task<SettingWriteResult> SetAsync(Guid tenantId, Guid? rooftopId, string key, string value, EditableBy tier = EditableBy.Dealer, string? reason = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await Service.SetAsync(db, tenantId, rooftopId, key, value, tier, reason, default);
    }

    [Fact]
    public void Catalog_contains_every_key_read_by_code()
    {
        var constants = typeof(SettingKeys).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.NotEmpty(constants);
        foreach (var key in constants)
            Assert.True(SettingsCatalog.All.ContainsKey(key), $"SettingKeys.{key} is not in the catalog");
        foreach (var key in Plan3ReaderKeys)
        {
            Assert.Contains(key, constants);
            Assert.True(SettingsCatalog.All.ContainsKey(key), $"{key} is read by code but not in the catalog");
        }

        // Existing keys keep their Plan 3 names (no renames in v1).
        Assert.Equal(
            ["AppointmentReminderHours", "AppointmentReminderTemplateId", "CampaignAudienceScope", "LeadResponseSlaMinutes", "PostalAddress",
             "QuietHoursEnd", "QuietHoursStart", "TimeZone"],
            Plan3ReaderKeys.Distinct().Order(StringComparer.Ordinal));

        // Tiers (brief): CampaignAudienceScope and TimeZone are Operator; the other Plan 3 keys and the new keys are Dealer.
        Assert.Equal(EditableBy.Operator, SettingsCatalog.All[SettingKeys.CampaignAudienceScope].EditableBy);
        Assert.Equal(EditableBy.Operator, SettingsCatalog.All[SettingKeys.TimeZone].EditableBy);
        foreach (var key in Plan3ReaderKeys.Except([SettingKeys.CampaignAudienceScope, SettingKeys.TimeZone]))
            Assert.Equal(EditableBy.Dealer, SettingsCatalog.All[key].EditableBy);

        Assert.Equal((EditableBy.Dealer, SettingScope.Rooftop), Tier(SettingKeys.EmailSenderDisplayName));
        Assert.Equal((EditableBy.Dealer, SettingScope.Both), Tier(SettingKeys.SmsSenderName));
        Assert.Equal((EditableBy.Dealer, SettingScope.Rooftop), Tier(SettingKeys.SmsCampaignRatePerMinute));
        Assert.Equal("email.senderDisplayName", SettingKeys.EmailSenderDisplayName);
        Assert.Equal("sms.senderName", SettingKeys.SmsSenderName);
        Assert.Equal("sms.campaignRatePerMinute", SettingKeys.SmsCampaignRatePerMinute);

        // The audience scope's enum values are the reader's.
        Assert.Equal([AudienceScope.OwnStores, AudienceScope.Group], SettingsCatalog.All[SettingKeys.CampaignAudienceScope].EnumValues);
        Assert.Equal(SettingType.Enum, SettingsCatalog.All[SettingKeys.CampaignAudienceScope].Type);

        static (EditableBy, SettingScope) Tier(string key) => (SettingsCatalog.All[key].EditableBy, SettingsCatalog.All[key].Scope);
    }

    [Theory]
    [InlineData("sms.apiKey")]
    [InlineData("email.ApiKey")]
    [InlineData("webhookSecret")]
    [InlineData("sms.authToken")]
    [InlineData("smtpPassword")]
    [InlineData("sms.api_key")]
    [InlineData("email.API-KEY")]
    [InlineData("partnerCredential")]
    [InlineData("dkim.privateKey")]
    [InlineData("dkim.private_key")]
    [InlineData("dkim.Private-Key")]
    // Final fix wave (T13).
    [InlineData("smtp.passwd")]
    [InlineData("ftpPwd")]
    public void Catalog_refuses_secret_like_keys(string key)
    {
        var e = Assert.Throws<InvalidOperationException>(() => SettingsCatalog.Create([new SettingDefinition(key, SettingType.String, null, SettingScope.Tenant, EditableBy.Dealer)]));
        Assert.Contains(key, e.Message, StringComparison.Ordinal);

        // A harmless key builds; a duplicate does not.
        Assert.Single(SettingsCatalog.Create([new SettingDefinition("sms.senderLabel", SettingType.String, null, SettingScope.Tenant, EditableBy.Dealer)]));
        Assert.Throws<InvalidOperationException>(() => SettingsCatalog.Create(
        [
            new SettingDefinition("x", SettingType.String, null, SettingScope.Tenant, EditableBy.Dealer),
            new SettingDefinition("x", SettingType.String, null, SettingScope.Tenant, EditableBy.Dealer),
        ]));
    }

    [Fact]
    public async Task Rooftop_value_overrides_tenant_then_default()
    {
        var (tenantId, a, b) = await TenantAsync();

        static EffectiveSetting Of(IReadOnlyList<EffectiveSetting> all, string key) => Assert.Single(all, s => s.Key == key);

        // Default first.
        var initial = await Service.GetEffectiveAsync(tenantId, a, default);
        Assert.Equal(("15", "default"), (Of(initial, SettingKeys.LeadResponseSlaMinutes).Value, Of(initial, SettingKeys.LeadResponseSlaMinutes).Source));
        Assert.Equal(SettingsCatalog.All.Count, initial.Count);

        // A tenant row, then a rooftop row for A only.
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, null, SettingKeys.LeadResponseSlaMinutes, "30"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.LeadResponseSlaMinutes, " 45 "));

        var atA = Of(await Service.GetEffectiveAsync(tenantId, a, default), SettingKeys.LeadResponseSlaMinutes);
        var atB = Of(await Service.GetEffectiveAsync(tenantId, b, default), SettingKeys.LeadResponseSlaMinutes);
        var atTenant = Of(await Service.GetEffectiveAsync(tenantId, null, default), SettingKeys.LeadResponseSlaMinutes);
        Assert.Equal(("45", "rooftop"), (atA.Value, atA.Source));
        Assert.Equal(("30", "tenant"), (atB.Value, atB.Source));
        Assert.Equal(("30", "tenant"), (atTenant.Value, atTenant.Source));
        Assert.True(atA.EditableByCaller);

        // The Plan 3 reader sees the same values (the write invalidated its cache).
        var snapshot = await _api.Services.GetRequiredService<DealerPlatform.Caching.ITenantSettingsCache>().GetAsync(tenantId, default);
        Assert.Equal(TimeSpan.FromMinutes(45), LeadProcessor.ResponseSla(snapshot, a, out _));
        Assert.Equal(TimeSpan.FromMinutes(30), LeadProcessor.ResponseSla(snapshot, b, out _));

        // Caller tier: a Dealer may not edit an Operator key; an Operator may.
        Assert.False(Of(await Service.GetEffectiveAsync(tenantId, a, default), SettingKeys.TimeZone).EditableByCaller);
        Assert.True(Of(await Service.GetEffectiveAsync(tenantId, a, EditableBy.Operator, default), SettingKeys.TimeZone).EditableByCaller);
    }

    [Fact]
    public async Task Quiet_hours_cannot_widen()
    {
        var (tenantId, a, _) = await TenantAsync();

        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.QuietHoursStart, "07:59"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.QuietHoursEnd, "21:01"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, null, SettingKeys.QuietHoursEnd, "23:00"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.QuietHoursStart, "9pm"));

        // Narrowing is fine, and the value is normalised to HH:mm.
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.QuietHoursStart, "9:30"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.QuietHoursEnd, "20:00"));
        var effective = await Service.GetEffectiveAsync(tenantId, a, default);
        Assert.Equal("09:30", Assert.Single(effective, s => s.Key == SettingKeys.QuietHoursStart).Value);

        // The window may not become empty: start must stay before the effective end.
        var empty = Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.QuietHoursStart, "20:00"));
        Assert.Contains(SettingKeys.QuietHoursEnd, empty.Message, StringComparison.Ordinal);

        var snapshot = await _api.Services.GetRequiredService<DealerPlatform.Caching.ITenantSettingsCache>().GetAsync(tenantId, default);
        Assert.Equal(new QuietHoursWindow(new TimeOnly(9, 30), new TimeOnly(20, 0)), QuietHoursWindow.Resolve(snapshot, a));
    }

    [Fact]
    public async Task Writes_check_tier_scope_enum_and_key()
    {
        var (tenantId, a, _) = await TenantAsync();

        Assert.IsType<SettingWriteResult.UnknownKey>(await SetAsync(tenantId, null, "NoSuchKey", "1"));
        Assert.IsType<SettingWriteResult.NotEditable>(await SetAsync(tenantId, null, SettingKeys.CampaignAudienceScope, "Group"));
        Assert.IsType<SettingWriteResult.ReasonRequired>(await SetAsync(tenantId, null, SettingKeys.CampaignAudienceScope, "Group", EditableBy.Operator, "  "));

        // Scope: a Tenant key with a rooftop, a Rooftop key without one.
        Assert.IsType<SettingWriteResult.WrongScope>(await SetAsync(tenantId, a, SettingKeys.CampaignAudienceScope, "Group", EditableBy.Operator, "contract 12"));
        Assert.IsType<SettingWriteResult.WrongScope>(await SetAsync(tenantId, null, SettingKeys.SmsCampaignRatePerMinute, "60"));

        // Enum values: unknown rejected; known stored in canonical case.
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, null, SettingKeys.CampaignAudienceScope, "Everyone", EditableBy.Operator, "contract 12"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, null, SettingKeys.CampaignAudienceScope, "group", EditableBy.Operator, "contract 12"));
        Assert.Equal("Group", Assert.Single(await Service.GetEffectiveAsync(tenantId, null, default), s => s.Key == SettingKeys.CampaignAudienceScope).Value);

        // Rate: a positive int up to 6000.
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.SmsCampaignRatePerMinute, "0"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.SmsCampaignRatePerMinute, "6001"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.SmsCampaignRatePerMinute, "6000"));

        // Plan 3 ranges and formats.
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.AppointmentReminderHours, (AppointmentService.MaxReminderHours + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.LeadResponseSlaMinutes, (LeadProcessor.MaxSlaMinutes + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.AppointmentReminderTemplateId, "not-a-guid"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, null, SettingKeys.TimeZone, "Mars/Olympus_Mons", EditableBy.Operator, "move"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.TimeZone, "Pacific Standard Time", EditableBy.Operator, "move"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, a, SettingKeys.EmailSenderDisplayName, "Line\r\nBcc: x"));

        // A rooftop of no tenant (or another tenant's) is not found.
        Assert.IsType<SettingWriteResult.RooftopNotFound>(await SetAsync(tenantId, Guid.NewGuid(), SettingKeys.SmsSenderName, "Main Street"));
    }

    [Fact]
    public async Task Tenant_quiet_hours_write_cannot_empty_a_rooftop_window()
    {
        var (tenantId, a, b) = await TenantAsync();

        // Rooftop A overrides only the end; rooftop B overrides both keys.
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.QuietHoursEnd, "10:00"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, b, SettingKeys.QuietHoursStart, "09:00"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, b, SettingKeys.QuietHoursEnd, "10:00"));

        // A tenant start of 11:00 would leave A with 11:00-10:00: refused, naming the rooftop (by name, not personal data).
        var refused = Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenantId, null, SettingKeys.QuietHoursStart, "11:00"));
        Assert.Contains("Settings", refused.Message, StringComparison.Ordinal); // rooftop A's name starts with the tenant's name
        Assert.DoesNotContain("Second", refused.Message, StringComparison.Ordinal); // B overrides both: unaffected

        // Once A overrides the start too, A no longer depends on the tenant start, and B never did: the same write goes through.
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, a, SettingKeys.QuietHoursStart, "08:30"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenantId, null, SettingKeys.QuietHoursStart, "11:00"));

        // The reverse key: a rooftop overriding only the start blocks a tenant end at or before it.
        var (tenant2, c, _) = await TenantAsync();
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenant2, c, SettingKeys.QuietHoursStart, "15:00"));
        Assert.IsType<SettingWriteResult.Invalid>(await SetAsync(tenant2, null, SettingKeys.QuietHoursEnd, "14:00"));
        Assert.IsType<SettingWriteResult.Ok>(await SetAsync(tenant2, null, SettingKeys.QuietHoursEnd, "16:00"));
    }

    [Fact]
    public async Task Effective_editable_accounts_for_scope()
    {
        var (tenantId, a, _) = await TenantAsync();
        static bool Editable(IReadOnlyList<EffectiveSetting> all, string key) => Assert.Single(all, s => s.Key == key).EditableByCaller;

        var tenantLevel = await Service.GetEffectiveAsync(tenantId, null, EditableBy.Operator, default);
        var rooftopLevel = await Service.GetEffectiveAsync(tenantId, a, EditableBy.Operator, default);
        Assert.False(Editable(tenantLevel, SettingKeys.SmsCampaignRatePerMinute)); // Rooftop scope, no rooftop
        Assert.True(Editable(rooftopLevel, SettingKeys.SmsCampaignRatePerMinute));
        Assert.True(Editable(tenantLevel, SettingKeys.CampaignAudienceScope));
        Assert.False(Editable(rooftopLevel, SettingKeys.CampaignAudienceScope)); // Tenant scope, with a rooftop
        Assert.True(Editable(tenantLevel, SettingKeys.SmsSenderName));
        Assert.True(Editable(rooftopLevel, SettingKeys.SmsSenderName)); // Both
    }

    [Fact]
    public async Task Reason_too_long_is_a_reason_error_and_audit_actor_scope_restores()
    {
        var (tenantId, _, _) = await TenantAsync();
        var tooLong = await SetAsync(tenantId, null, SettingKeys.CampaignAudienceScope, "Group", EditableBy.Operator, new string('r', 501));
        Assert.IsType<SettingWriteResult.InvalidReason>(tooLong);

        await using var db = TenantScope.Create(Sql, tenantId);
        var outer = new DealerPlatform.Data.Auditing.AuditActor("System", null);
        db.AuditActor = outer;
        using (db.BeginAuditActor(new DealerPlatform.Data.Auditing.AuditActor("Operator", "x")))
            Assert.Equal("Operator", db.AuditActor!.Tier);
        Assert.Same(outer, db.AuditActor);

        // The service restores it too.
        Assert.IsType<SettingWriteResult.Ok>(await Service.SetAsync(db, tenantId, null, SettingKeys.PostalAddress, "1 Main St", EditableBy.Dealer, null, default));
        Assert.Same(outer, db.AuditActor);
    }
}
