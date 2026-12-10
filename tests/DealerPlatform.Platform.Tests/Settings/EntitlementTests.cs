using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Settings;

/// <summary>
/// Plan 4 Task 4: contract entitlements (<c>platform.TenantEntitlement</c>): effective-dated resolution (rooftop row, tenant row,
/// default), overlap rejection, the clamp of <c>sms.enabled</c>/<c>email.enabled</c>, operator-only writes (dp_app may only read; the
/// ops path writes as dp_platform) and ending with an audit trail.
/// </summary>
[Collection("platform")]
public sealed class EntitlementTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string EntitlementOverlap = "https://dealer-platform/errors/entitlement-overlap";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private static readonly string[] Configure = ["crm.configure"];

    /// <summary>A fixed instant on a whole second (columns are datetime2(3)).</summary>
    private static readonly DateTime T0 = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private EntitlementService Entitlements => _api.Services.GetRequiredService<EntitlementService>();

    private EffectiveSettings Effective => _api.Services.GetRequiredService<EffectiveSettings>();

    private SettingsService Settings => _api.Services.GetRequiredService<SettingsService>();

    private DateTime Now => DateTime.SpecifyKind(new DateTime(_api.Time.GetUtcNow().UtcDateTime.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync()
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(Sql, "Entitlements " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    /// <summary>A context on the platform login (dp_platform), as the ops endpoints use.</summary>
    private PlatformDbContext OpsDb(Guid tenantId) => TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);

    private async Task<EntitlementWriteResult> GrantAsync(
        Guid tenantId, Guid? rooftopId, string key, string value, DateTime from, DateTime? to, string contractRef = "MSA-TEST-1", string reason = "Signed order form")
    {
        await using var db = OpsDb(tenantId);
        return await Entitlements.GrantAsync(db, tenantId, rooftopId, key, value, from, to, contractRef, reason, default);
    }

    private static Guid Granted(EntitlementWriteResult result) =>
        Assert.IsType<EntitlementWriteResult.Ok>(result).EntitlementId;

    private Task<string> GetAsync(Guid tenantId, Guid? rooftopId, string key, DateTime asOf) =>
        Entitlements.GetAsync(tenantId, rooftopId, key, asOf, default);

    private async Task<SignedInUser> DealerAsync(Guid tenantId, params Guid[] rooftops)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "Configure " + Guid.NewGuid().ToString("N")[..6] };
        db.Add(role);
        foreach (var permissionId in await db.Set<Permission>().Where(p => Configure.Contains(p.Code)).Select(p => p.Id).ToListAsync())
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = user.UserId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
        return user;
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string? type = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        if (type is not null)
            Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string? ifMatch = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        return client.SendAsync(request);
    }

    private async Task<int> CountAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantEntitlement WHERE TenantId = @t", ("@t", tenantId)))!;
    }

    [Fact]
    public async Task Resolution_uses_period_containing_now()
    {
        var (tenantId, a, _) = await TenantAsync();
        Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, "1000", T0, T0.AddDays(30)));
        Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, "2500", T0.AddDays(30), null));

        // Before any period: the catalog default; inside each half-open period: its value; the boundary belongs to the later period.
        Assert.Equal("0", await GetAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, T0.AddSeconds(-1)));
        Assert.Equal("1000", await GetAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, T0));
        Assert.Equal("1000", await GetAsync(tenantId, a, EntitlementKeys.SmsMonthlyAllowance, T0.AddDays(30).AddMilliseconds(-1)));
        Assert.Equal("2500", await GetAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, T0.AddDays(30)));
        Assert.Equal("2500", await GetAsync(tenantId, a, EntitlementKeys.SmsMonthlyAllowance, T0.AddYears(5)));

        // Other keys keep their defaults.
        Assert.Equal("1", await GetAsync(tenantId, a, EntitlementKeys.SmsNumbersPerRooftop, T0));
        Assert.Equal("false", await GetAsync(tenantId, a, EntitlementKeys.SmsIncluded, T0));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => GetAsync(tenantId, a, "sms.noSuchThing", T0));

        // The catalog (brief values, verbatim).
        Assert.Equal(
            new Dictionary<string, (EntitlementType, string)>
            {
                ["sms.included"] = (EntitlementType.Bool, "false"),
                ["email.included"] = (EntitlementType.Bool, "false"),
                ["sms.monthlyAllowance"] = (EntitlementType.Int, "0"),
                ["email.monthlyAllowance"] = (EntitlementType.Int, "0"),
                ["sms.numbersPerRooftop"] = (EntitlementType.Int, "1"),
                ["allowance.blockEssential"] = (EntitlementType.Bool, "false"),
                ["sms.separateSubaccount"] = (EntitlementType.Bool, "false"),
                ["sms.campaignPerRooftop"] = (EntitlementType.Bool, "false"),
                ["sms.allowThirdPartyLeadConsent"] = (EntitlementType.Bool, "false"),
                ["sms.dealerOwnedAccount"] = (EntitlementType.Bool, "false"),
                ["email.dealerOwnedAccount"] = (EntitlementType.Bool, "false"),
            },
            EntitlementCatalog.All.ToDictionary(kv => kv.Key, kv => (kv.Value.Type, kv.Value.Default)));

        // "Now" is the app clock: a period around now applies, and stops applying once the clock passes its end.
        var now = Now;
        Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsIncluded, "true", now.AddHours(-1), now.AddHours(1)));
        Assert.True(await Effective.SmsEnabledAsync(tenantId, a, default));
        _api.Time.Advance(TimeSpan.FromHours(2));
        Assert.False(await Effective.SmsEnabledAsync(tenantId, a, default));
    }

    [Fact]
    public async Task Overlapping_periods_rejected()
    {
        var (tenantId, a, _) = await TenantAsync();
        const string key = EntitlementKeys.EmailMonthlyAllowance;
        Granted(await GrantAsync(tenantId, null, key, "500", T0, T0.AddDays(30)));

        // Same tenant, level and key: any intersection of [from, to) is refused; a null end is open-ended.
        Assert.IsType<EntitlementWriteResult.Overlap>(await GrantAsync(tenantId, null, key, "600", T0.AddDays(10), T0.AddDays(40)));
        Assert.IsType<EntitlementWriteResult.Overlap>(await GrantAsync(tenantId, null, key, "600", T0.AddDays(-10), T0.AddDays(1)));
        Assert.IsType<EntitlementWriteResult.Overlap>(await GrantAsync(tenantId, null, key, "600", T0.AddDays(-10), null));
        Assert.IsType<EntitlementWriteResult.Overlap>(await GrantAsync(tenantId, null, key, "600", T0.AddDays(5), T0.AddDays(6)));

        // Adjacent periods touch without overlapping (half-open).
        Granted(await GrantAsync(tenantId, null, key, "600", T0.AddDays(30), null));
        Granted(await GrantAsync(tenantId, null, key, "400", T0.AddDays(-10), T0));
        Assert.IsType<EntitlementWriteResult.Overlap>(await GrantAsync(tenantId, null, key, "700", T0.AddDays(60), T0.AddDays(90)));

        // Another level, another key or another tenant does not overlap.
        Granted(await GrantAsync(tenantId, a, key, "900", T0, null));
        Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsMonthlyAllowance, "900", T0, null));
        var (other, _, _) = await TenantAsync();
        Granted(await GrantAsync(other, null, key, "900", T0, null));
        Assert.Equal(5, await CountAsync(tenantId));

        // Validation (typed by the catalog; contract reference and reason required).
        Assert.IsType<EntitlementWriteResult.UnknownKey>(await GrantAsync(tenantId, null, "sms.noSuchThing", "1", T0.AddYears(2), null));
        foreach (var (k, v) in new[] { (EntitlementKeys.SmsNumbersPerRooftop, "-1"), (EntitlementKeys.SmsNumbersPerRooftop, "two"), (EntitlementKeys.SmsIncluded, "yes"), (EntitlementKeys.SmsIncluded, "") })
            Assert.Equal("value", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, k, v, T0.AddYears(2), null)).Field);
        Assert.Equal("effectiveTo", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, "true", T0, T0)).Field);
        Assert.Equal("contractRef", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, "true", T0, null, contractRef: " ")).Field);
        Assert.Equal("contractRef", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, "true", T0, null, contractRef: new string('c', 101))).Field);
        Assert.Equal("reason", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, "true", T0, null, reason: "")).Field);
        Assert.Equal("reason", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, "true", T0, null, reason: new string('r', 501))).Field);
        // Plan 5 Task 7: the dealer-owned account keys are tenant-level only (a rooftop grant is refused).
        Assert.True(EntitlementCatalog.All[EntitlementKeys.SmsDealerOwnedAccount].TenantLevelOnly);
        foreach (var k in new[] { EntitlementKeys.SmsDealerOwnedAccount, EntitlementKeys.EmailDealerOwnedAccount })
            Assert.Equal("rooftopId", Assert.IsType<EntitlementWriteResult.Invalid>(await GrantAsync(tenantId, a, k, "true", T0.AddYears(2), null)).Field);
        Assert.Equal(5, await CountAsync(tenantId));

        // Values are stored normalised.
        var id = Granted(await GrantAsync(tenantId, a, EntitlementKeys.SmsIncluded, " TRUE ", T0, null));
        await using (var db = OpsDb(tenantId))
            Assert.Equal("true", (await db.Set<TenantEntitlement>().SingleAsync(e => e.Id == id)).Value);

        // Concurrent overlapping grants: exactly one wins.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            GrantAsync(tenantId, a, EntitlementKeys.SmsCampaignPerRooftop, "true", T0.AddDays(i), null)));
        Assert.Single(results.OfType<EntitlementWriteResult.Ok>());
        Assert.Equal(3, results.OfType<EntitlementWriteResult.Overlap>().Count());
    }

    [Fact]
    public async Task Rooftop_entitlement_overrides_tenant()
    {
        var (tenantId, a, b) = await TenantAsync();
        const string key = EntitlementKeys.SmsNumbersPerRooftop;
        Granted(await GrantAsync(tenantId, null, key, "2", T0, null));
        Granted(await GrantAsync(tenantId, a, key, "5", T0.AddDays(10), T0.AddDays(20)));

        Assert.Equal("5", await GetAsync(tenantId, a, key, T0.AddDays(15)));
        Assert.Equal("2", await GetAsync(tenantId, a, key, T0.AddDays(25)));
        Assert.Equal("2", await GetAsync(tenantId, a, key, T0.AddDays(5)));
        Assert.Equal("2", await GetAsync(tenantId, b, key, T0.AddDays(15)));
        Assert.Equal("2", await GetAsync(tenantId, null, key, T0.AddDays(15)));
        Assert.Equal("1", await GetAsync(tenantId, a, key, T0.AddDays(-1)));

        // A rooftop-only grant applies at that rooftop alone.
        Granted(await GrantAsync(tenantId, b, EntitlementKeys.SmsSeparateSubaccount, "true", T0, null));
        Assert.Equal("true", await GetAsync(tenantId, b, EntitlementKeys.SmsSeparateSubaccount, T0.AddDays(1)));
        Assert.Equal("false", await GetAsync(tenantId, a, EntitlementKeys.SmsSeparateSubaccount, T0.AddDays(1)));
        Assert.Equal("false", await GetAsync(tenantId, null, EntitlementKeys.SmsSeparateSubaccount, T0.AddDays(1)));

        // Entitlements of another tenant are invisible, and its rooftop cannot be named.
        var (other, otherRooftop, _) = await TenantAsync();
        Assert.Equal("1", await GetAsync(other, otherRooftop, key, T0.AddDays(15)));
        Assert.IsType<EntitlementWriteResult.RooftopNotFound>(await GrantAsync(tenantId, otherRooftop, key, "9", T0, null));
    }

    [Fact]
    public async Task Sms_enabled_requires_entitlement_and_dealer_switch()
    {
        var (tenantId, a, b) = await TenantAsync();

        // The catalog: Dealer switches at the rooftop, default on.
        foreach (var key in new[] { SettingKeys.SmsEnabled, SettingKeys.EmailEnabled })
        {
            var d = SettingsCatalog.All[key];
            Assert.Equal((SettingType.Bool, "true", SettingScope.Rooftop, EditableBy.Dealer), (d.Type, d.Default, d.Scope, d.EditableBy));
        }
        Assert.Equal(("sms.enabled", "email.enabled"), (SettingKeys.SmsEnabled, SettingKeys.EmailEnabled));

        // Not included: off, and the effective view says the entitlement clamped the dealer's (default) switch.
        Assert.False(await Effective.SmsEnabledAsync(tenantId, a, default));
        Assert.False(await Effective.EmailEnabledAsync(tenantId, a, default));
        var sms = (await Settings.GetEffectiveAsync(tenantId, a, EditableBy.Dealer, default)).Single(s => s.Key == SettingKeys.SmsEnabled);
        Assert.Equal(("false", SettingSources.EntitlementClamped, true), (sms.Value, sms.Source, sms.EditableByCaller));

        // Included from yesterday, open-ended: the dealer's default switch applies.
        Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsIncluded, "true", Now.AddDays(-1), null));
        Assert.True(await Effective.SmsEnabledAsync(tenantId, a, default));
        Assert.True(await Effective.SmsEnabledAsync(tenantId, b, default));
        sms = (await Settings.GetEffectiveAsync(tenantId, a, EditableBy.Dealer, default)).Single(s => s.Key == SettingKeys.SmsEnabled);
        Assert.Equal(("true", SettingSources.Default), (sms.Value, sms.Source));

        // Validators see the real entitlement values.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var context = await Settings.ContextAsync(db, tenantId, a, default);
            Assert.Equal("true", context.Entitlement(EntitlementKeys.SmsIncluded));
            Assert.Equal("false", context.Entitlement(EntitlementKeys.EmailIncluded));
            Assert.Null(context.Entitlement("sms.noSuchThing"));
        }

        // The dealer switches SMS off at rooftop A: off there (its own choice, not a clamp), still on at B.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<SettingWriteResult.Ok>(await Settings.SetAsync(db, tenantId, a, SettingKeys.SmsEnabled, "false", EditableBy.Dealer, null, default));
        Assert.False(await Effective.SmsEnabledAsync(tenantId, a, default));
        Assert.True(await Effective.SmsEnabledAsync(tenantId, b, default));
        sms = (await Settings.GetEffectiveAsync(tenantId, a, EditableBy.Dealer, default)).Single(s => s.Key == SettingKeys.SmsEnabled);
        Assert.Equal(("false", SettingSources.Rooftop), (sms.Value, sms.Source));

        // Email: included at rooftop B only.
        Granted(await GrantAsync(tenantId, b, EntitlementKeys.EmailIncluded, "true", Now.AddDays(-1), null));
        Assert.False(await Effective.EmailEnabledAsync(tenantId, a, default));
        Assert.True(await Effective.EmailEnabledAsync(tenantId, b, default));
        var email = (await Settings.GetEffectiveAsync(tenantId, a, EditableBy.Dealer, default)).Single(s => s.Key == SettingKeys.EmailEnabled);
        Assert.Equal(("false", SettingSources.EntitlementClamped), (email.Value, email.Source));
    }

    [Fact]
    public async Task Dealer_cannot_read_or_write_entitlements_via_api()
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);
        var grant = new { key = EntitlementKeys.SmsIncluded, value = "true", effectiveFrom = Now.AddDays(-1), contractRef = "MSA-1", reason = "Order form" };

        // No dealer endpoint; the ops endpoints refuse a tenant user.
        Assert.Equal(HttpStatusCode.NotFound, (await dealer.Client.GetAsync("/api/entitlements")).StatusCode);
        await ProblemAsync(await dealer.Client.GetAsync($"/ops/tenants/{tenantId}/entitlements"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await PostAsync(dealer.Client, $"/ops/tenants/{tenantId}/entitlements", grant), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await PostAsync(dealer.Client, $"/ops/tenants/{tenantId}/entitlements/{Guid.NewGuid()}/end", new { endAt = T0, reason = "x" }),
            HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await CountAsync(tenantId));

        // An impersonating operator is refused too.
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        await ProblemAsync(await PostAsync(op.Client, $"/ops/tenants/{tenantId}/entitlements", grant, impersonate: tenantId), HttpStatusCode.Forbidden, Forbidden);
        var get = new HttpRequestMessage(HttpMethod.Get, $"/ops/tenants/{tenantId}/entitlements");
        get.Headers.Add("X-Impersonate-Tenant", tenantId.ToString());
        await ProblemAsync(await op.Client.SendAsync(get), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await CountAsync(tenantId));

        // dp_app (the dealer API's and the Workers' login) may not write the table at all: the manifest gives it SELECT only.
        await using (var app = TenantScope.Create(Sql, tenantId))
        {
            var e = await Assert.ThrowsAsync<DbUpdateException>(() =>
                Entitlements.GrantAsync(app, tenantId, null, EntitlementKeys.SmsIncluded, "true", T0, null, "MSA-1", "Order form", default));
            Assert.True(e.InnerException is SqlException s && Db.IsPermissionDenied(s), e.InnerException?.Message);
        }
        Assert.Equal(0, await CountAsync(tenantId));

        // The operator writes through the ops path (dp_platform).
        var created = await JsonAsync(await PostAsync(op.Client, $"/ops/tenants/{tenantId}/entitlements", grant), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(1, await CountAsync(tenantId));

        await using (var app = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
        {
            Assert.Equal(1, (int)(await Db.ScalarAsync(app, "SELECT COUNT(*) FROM platform.TenantEntitlement"))!);
            foreach (var statement in new[]
                     {
                         "INSERT platform.TenantEntitlement (Id, TenantId, [Key], Value, EffectiveFrom, ContractRef, Reason, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, N'sms.included', N'true', SYSUTCDATETIME(), N'x', N'x', SYSUTCDATETIME(), SYSUTCDATETIME())",
                         "UPDATE platform.TenantEntitlement SET Value = N'false' WHERE TenantId = @t",
                         "UPDATE platform.TenantEntitlement SET EffectiveTo = SYSUTCDATETIME() WHERE TenantId = @t",
                         "DELETE platform.TenantEntitlement WHERE TenantId = @t",
                     })
            {
                var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app, statement, ("@t", tenantId)));
                Assert.True(Db.IsPermissionDenied(e), $"dp_app {statement}: expected permission denied, got {e.Number}");
            }
        }

        // Even the platform login cannot delete an entitlement or rewrite its terms: it may only end it.
        await using (var platformLogin = await Db.OpenAsync(Sql.PlatformConnectionString, tenantId))
        {
            foreach (var statement in new[]
                     {
                         "DELETE platform.TenantEntitlement WHERE TenantId = @t",
                         "UPDATE platform.TenantEntitlement SET Value = N'false' WHERE TenantId = @t",
                         "UPDATE platform.TenantEntitlement SET EffectiveFrom = SYSUTCDATETIME() WHERE TenantId = @t",
                         "UPDATE platform.TenantEntitlement SET ContractRef = N'other' WHERE TenantId = @t",
                     })
            {
                var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(platformLogin, statement, ("@t", tenantId)));
                Assert.True(Db.IsPermissionDenied(e), $"dp_platform {statement}: expected permission denied, got {e.Number}");
            }
        }
        await using (var db = OpsDb(tenantId))
            Assert.Equal("true", (await db.Set<TenantEntitlement>().SingleAsync(x => x.Id == id)).Value);

        // The dealer sees the outcome only as the effective switch.
        var list = await JsonAsync(await dealer.Client.GetAsync($"/api/settings?rooftopId={a}"));
        var sms = list.EnumerateArray().Single(e => e.GetProperty("key").GetString() == SettingKeys.SmsEnabled);
        Assert.Equal("true", sms.GetProperty("value").GetString());
    }

    [Fact]
    public async Task End_sets_effective_to_and_audits()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var basePath = $"/ops/tenants/{tenantId}/entitlements";
        const string key = EntitlementKeys.SmsAllowThirdPartyLeadConsent;

        var created = await PostAsync(op.Client, basePath,
            new { key, value = "true", effectiveFrom = T0, contractRef = "MSA-0042", reason = "Indemnity acknowledged" });
        var view = await JsonAsync(created, HttpStatusCode.Created);
        var id = view.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag?.Tag;
        Assert.NotNull(etag);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("effectiveTo").ValueKind);

        // Ops request validation and overlap.
        await ProblemAsync(await PostAsync(op.Client, basePath, new { key, value = "true", effectiveFrom = T0.AddDays(1), contractRef = "MSA-0043", reason = "Again" }),
            HttpStatusCode.Conflict, EntitlementOverlap);
        await ProblemAsync(await PostAsync(op.Client, basePath, new { key = "sms.noSuchThing", value = "true", effectiveFrom = T0, contractRef = "x", reason = "x" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        var noContract = await ProblemAsync(await PostAsync(op.Client, basePath, new { key, value = "true", effectiveFrom = T0.AddYears(3), reason = "x" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(noContract.GetProperty("errors").TryGetProperty("contractRef", out _), noContract.GetRawText());
        await ProblemAsync(await PostAsync(op.Client, basePath, new { key, value = "true", contractRef = "x", reason = "x" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await PostAsync(op.Client, $"/ops/tenants/{Guid.NewGuid()}/entitlements", new { key, value = "true", effectiveFrom = T0, contractRef = "x", reason = "x" }),
            HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PostAsync(op.Client, basePath, new { rooftopId = Guid.NewGuid(), key, value = "true", effectiveFrom = T0, contractRef = "x", reason = "x" }),
            HttpStatusCode.NotFound, NotFound);

        // Ending: reason required; If-Match required (428) and checked (412); the end must lie within the period.
        var endPath = $"{basePath}/{id}/end";
        var noReason = await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddDays(5) }, etag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(noReason.GetProperty("errors").TryGetProperty("reason", out _), noReason.GetRawText());
        await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddDays(5), reason = "Complaint rate" }), HttpStatusCode.PreconditionRequired);
        await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddDays(5), reason = "Complaint rate" }, "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed);
        // Plan 4 Task 8 fix round 2 (N1): a stale version is reported before the period rules (412, not 400), so a stale caller reloads.
        await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddSeconds(-1), reason = "Complaint rate" }, "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed);
        var early = await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddSeconds(-1), reason = "Complaint rate" }, etag),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(early.GetProperty("errors").TryGetProperty("endAt", out _), early.GetRawText());
        await ProblemAsync(await PostAsync(op.Client, $"{basePath}/{Guid.NewGuid()}/end", new { endAt = T0.AddDays(5), reason = "x" }, etag), HttpStatusCode.NotFound, NotFound);

        var ended = await PostAsync(op.Client, endPath, new { endAt = T0.AddDays(5), reason = "Complaint rate above threshold" }, etag);
        await ExpectAsync(ended, HttpStatusCode.NoContent);
        Assert.NotEqual(etag, ended.Headers.ETag?.Tag);
        Assert.Equal("true", await GetAsync(tenantId, a, key, T0.AddDays(5).AddMilliseconds(-1)));
        Assert.Equal("false", await GetAsync(tenantId, a, key, T0.AddDays(5)));

        // Never later than the current end; earlier (or exactly at the start) is fine. The kill switch uses the service directly.
        var late = await ProblemAsync(await PostAsync(op.Client, endPath, new { endAt = T0.AddDays(6), reason = "x" }, ended.Headers.ETag!.Tag),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(late.GetProperty("errors").TryGetProperty("endAt", out _), late.GetRawText());
        await using (var db = OpsDb(tenantId))
            Assert.IsType<EntitlementWriteResult.Ok>(await Entitlements.EndAsync(db, id, T0.AddDays(3), "Kill switch: opt-out rate", default));
        Assert.Equal("false", await GetAsync(tenantId, a, key, T0.AddDays(4)));

        // The list: every period, past, current and future, by key then start, each with its version and the new end.
        Granted(await GrantAsync(tenantId, null, key, "true", T0.AddDays(10), null));
        Granted(await GrantAsync(tenantId, a, EntitlementKeys.EmailIncluded, "true", T0.AddDays(-30), T0.AddDays(-1)));
        var list = (await JsonAsync(await op.Client.GetAsync(basePath))).EnumerateArray().ToList();
        Assert.Equal(
            [(EntitlementKeys.EmailIncluded, T0.AddDays(-30)), (key, T0), (key, T0.AddDays(10))],
            list.Select(e => (e.GetProperty("key").GetString()!, e.GetProperty("effectiveFrom").GetDateTime().ToUniversalTime())).ToList());
        Assert.Equal(T0.AddDays(3), list[1].GetProperty("effectiveTo").GetDateTime().ToUniversalTime());
        Assert.Equal(("MSA-0042", "Indemnity acknowledged"), (list[1].GetProperty("contractRef").GetString(), list[1].GetProperty("reason").GetString()));
        Assert.False(string.IsNullOrEmpty(list[1].GetProperty("rowVersion").GetString()));
        Assert.Equal(a, list[0].GetProperty("rooftopId").GetGuid());

        // Audit: the entity rows carry the Operator tier and the grant's / end's reason; the Ops: rows name the operator.
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT Action, ActorTier, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantEntitlement' AND EntityId = @id AND Action NOT LIKE N'Ops:%' ORDER BY At, Id",
            ("@t", tenantId), ("@id", id));
        Assert.Equal(3, rows.Count);
        Assert.Equal(("Insert", "Operator", "Indemnity acknowledged"), ((string)rows[0][0]!, (string?)rows[0][1], (string?)rows[0][2]));
        Assert.Equal(("Update", "Operator", "Complaint rate above threshold"), ((string)rows[1][0]!, (string?)rows[1][1], (string?)rows[1][2]));
        Assert.Contains("EffectiveTo", (string)rows[1][3]!, StringComparison.Ordinal);
        Assert.Equal(("Update", "Operator", "Kill switch: opt-out rate"), ((string)rows[2][0]!, (string?)rows[2][1], (string?)rows[2][2]));

        var ops = await Db.QueryAsync(admin,
            "SELECT Action, ActorTier, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND EntityId = @id AND Action LIKE N'Ops:%' ORDER BY At, Id",
            ("@t", tenantId), ("@id", id));
        Assert.Equal(["Ops:GrantEntitlement", "Ops:EndEntitlement"], ops.Select(r => (string)r[0]!).ToArray());
        Assert.All(ops, r => Assert.Contains(op.AccountId.ToString(), (string)r[3]!, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(("Operator", "Complaint rate above threshold"), ((string?)ops[1][1], (string?)ops[1][2]));
    }

    // ---------------------------------------------------------------- replace (staff console Task 11)

    private static string ReplacePath(Guid tenantId, Guid id) => $"/ops/tenants/{tenantId}/entitlements/{id}/replace";

    private async Task<(Guid Id, string ETag)> GrantViaApiAsync(HttpClient client, Guid tenantId, object body)
    {
        var response = await PostAsync(client, $"/ops/tenants/{tenantId}/entitlements", body);
        var view = await JsonAsync(response, HttpStatusCode.Created);
        return (view.GetProperty("id").GetGuid(), response.Headers.ETag!.Tag);
    }

    private async Task<TenantEntitlement> RowAsync(Guid tenantId, Guid id)
    {
        await using var db = OpsDb(tenantId);
        return await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == id);
    }

    [Fact]
    public async Task Replace_swaps_periods_in_one_step_and_audits_both_halves()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        const string key = EntitlementKeys.SmsMonthlyAllowance;
        var started = Now.AddDays(-10);
        var (oldId, etag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key, value = "10000", effectiveFrom = started, contractRef = "MSA-0100", reason = "Original order" });

        var from = Now;
        var response = await PostAsync(op.Client, ReplacePath(tenantId, oldId),
            new { value = "15000", effectiveFrom = from, contractRef = "MSA-0101", reason = "Raised at renewal" }, etag);
        var view = await JsonAsync(response, HttpStatusCode.Created);
        var newId = view.GetProperty("id").GetGuid();
        Assert.NotEqual(oldId, newId);
        Assert.False(string.IsNullOrEmpty(response.Headers.ETag?.Tag));
        Assert.Equal((key, "15000", "MSA-0101", "Raised at renewal", "current"),
            (view.GetProperty("key").GetString(), view.GetProperty("value").GetString(), view.GetProperty("contractRef").GetString(),
                view.GetProperty("reason").GetString(), view.GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.Null, view.GetProperty("rooftopId").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("effectiveTo").ValueKind);
        Assert.Equal(from, view.GetProperty("effectiveFrom").GetDateTime().ToUniversalTime());

        // The old period ends exactly where the new one starts; its terms are untouched.
        var old = await RowAsync(tenantId, oldId);
        Assert.Equal(from, DateTime.SpecifyKind(old.EffectiveTo!.Value, DateTimeKind.Utc));
        Assert.Equal(("10000", "MSA-0100", "Original order"), (old.Value, old.ContractRef, old.Reason));
        Assert.Equal("10000", await GetAsync(tenantId, a, key, from.AddMilliseconds(-1)));
        Assert.Equal("15000", await GetAsync(tenantId, a, key, from));
        Assert.Equal("15000", await GetAsync(tenantId, null, key, from.AddYears(1)));
        Assert.Equal(2, await CountAsync(tenantId));

        // The old version is now stale.
        await ProblemAsync(await PostAsync(op.Client, ReplacePath(tenantId, oldId),
            new { value = "20000", effectiveFrom = from.AddDays(-1), contractRef = "x", reason = "x" }, etag), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        // Audit: an end (Update, old row) and a grant (Insert, new row), both with the Operator tier and the reason; the Ops: rows name the
        // operator and point at each other.
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var entity = await Db.QueryAsync(admin,
            "SELECT EntityId, Action, ActorTier, Reason FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantEntitlement' AND Action NOT LIKE N'Ops:%' ORDER BY At, Id",
            ("@t", tenantId));
        // (Rows of one transaction may share a timestamp, so they are compared as a set.)
        Assert.Equal(
            new HashSet<(Guid, string, string?, string?)>
            {
                (oldId, "Insert", "Operator", "Original order"), (oldId, "Update", "Operator", "Raised at renewal"), (newId, "Insert", "Operator", "Raised at renewal"),
            },
            entity.Select(r => ((Guid)r[0]!, (string)r[1]!, (string?)r[2], (string?)r[3])).ToHashSet());
        var ops = await Db.QueryAsync(admin,
            "SELECT EntityId, Action, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action LIKE N'Ops:%' ORDER BY At, Id", ("@t", tenantId));
        Assert.Equal(
            new HashSet<(Guid, string)> { (oldId, "Ops:GrantEntitlement"), (oldId, "Ops:EndEntitlement"), (newId, "Ops:GrantEntitlement") },
            ops.Select(r => ((Guid)r[0]!, (string)r[1]!)).ToHashSet());
        Assert.All(ops, r => Assert.Contains(op.AccountId.ToString(), (string)r[3]!, StringComparison.OrdinalIgnoreCase));
        var endRow = ops.Single(r => (Guid)r[0]! == oldId && (string)r[1]! == "Ops:EndEntitlement");
        var grantRow = ops.Single(r => (Guid)r[0]! == newId);
        Assert.Equal(("Raised at renewal", "Raised at renewal"), ((string?)endRow[2], (string?)grantRow[2]));
        Assert.Contains(newId.ToString(), (string)endRow[3]!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(oldId.ToString(), (string)grantRow[3]!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Replace_at_store_level_keeps_the_replaced_end()
    {
        var (tenantId, a, b) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        const string key = EntitlementKeys.SmsNumbersPerRooftop;
        Granted(await GrantAsync(tenantId, null, key, "2", T0, null));
        var (storeId, etag) = await GrantViaApiAsync(op.Client, tenantId,
            new { rooftopId = a, key, value = "3", effectiveFrom = T0, effectiveTo = T0.AddDays(30), contractRef = "MSA-0200", reason = "Store add-on" });

        var view = await JsonAsync(await PostAsync(op.Client, ReplacePath(tenantId, storeId),
            new { value = "4", effectiveFrom = T0.AddDays(10), contractRef = "MSA-0201", reason = "Store add-on raised" }, etag), HttpStatusCode.Created);
        Assert.Equal(a, view.GetProperty("rooftopId").GetGuid());
        Assert.Equal("future", view.GetProperty("state").GetString());
        Assert.Equal(T0.AddDays(30), view.GetProperty("effectiveTo").GetDateTime().ToUniversalTime());

        Assert.Equal(T0.AddDays(10), DateTime.SpecifyKind((await RowAsync(tenantId, storeId)).EffectiveTo!.Value, DateTimeKind.Utc));
        Assert.Equal("3", await GetAsync(tenantId, a, key, T0.AddDays(5)));
        Assert.Equal("4", await GetAsync(tenantId, a, key, T0.AddDays(10)));
        Assert.Equal("2", await GetAsync(tenantId, a, key, T0.AddDays(30)));
        Assert.Equal("2", await GetAsync(tenantId, b, key, T0.AddDays(15)));
        Assert.Equal(3, await CountAsync(tenantId));
    }

    [Fact]
    public async Task Replace_refusals_change_nothing()
    {
        var (tenantId, _, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        const string key = EntitlementKeys.EmailMonthlyAllowance;
        var (id, etag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key, value = "500", effectiveFrom = T0, effectiveTo = T0.AddDays(30), contractRef = "MSA-0300", reason = "Order" });
        var path = ReplacePath(tenantId, id);
        var good = new { value = "600", effectiveFrom = T0.AddDays(10), contractRef = "MSA-0301", reason = "Raised" };
        var audits = await AuditCountAsync(tenantId);

        async Task Unchanged()
        {
            var row = await RowAsync(tenantId, id);
            Assert.Equal(T0.AddDays(30), DateTime.SpecifyKind(row.EffectiveTo!.Value, DateTimeKind.Utc));
            Assert.Equal(etag, IfMatchOf(row.RowVersion));
            Assert.Equal(1, await CountAsync(tenantId));
            Assert.Equal(audits, await AuditCountAsync(tenantId));
        }

        // Concurrency: missing (428), stale or unquoted (412), checked before anything else.
        await ProblemAsync(await PostAsync(op.Client, path, good), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await PostAsync(op.Client, path, good, "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        await ProblemAsync(await PostAsync(op.Client, path, good, etag.Trim('"')), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        await ProblemAsync(await PostAsync(op.Client, path, new { value = "600", effectiveFrom = T0, contractRef = "x", reason = "x" }, "\"AAAAAAAAAAE=\""),
            HttpStatusCode.PreconditionFailed, PreconditionFailed);
        await Unchanged();

        // The grant half fails after the end half ran: the transaction rolls both back (the old period keeps its end and version).
        var badValue = await ProblemAsync(await PostAsync(op.Client, path, new { value = "-1", effectiveFrom = T0.AddDays(10), contractRef = "x", reason = "x" }, etag),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(badValue.GetProperty("errors").TryGetProperty("value", out _), badValue.GetRawText());
        var noContract = await ProblemAsync(await PostAsync(op.Client, path, new { value = "600", effectiveFrom = T0.AddDays(10), contractRef = " ", reason = "x" }, etag),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(noContract.GetProperty("errors").TryGetProperty("contractRef", out _), noContract.GetRawText());
        await Unchanged();

        // Request and period rules.
        foreach (var (body, field) in new (object, string)[]
                 {
                     (new { effectiveFrom = T0.AddDays(10), contractRef = "x", reason = "x" }, "value"),
                     (new { value = "600", contractRef = "x", reason = "x" }, "effectiveFrom"),
                     (new { value = "600", effectiveFrom = T0.AddDays(10), contractRef = "x" }, "reason"),
                     (new { value = "600", effectiveFrom = T0, contractRef = "x", reason = "x" }, "effectiveFrom"),
                     (new { value = "600", effectiveFrom = T0.AddDays(-1), contractRef = "x", reason = "x" }, "effectiveFrom"),
                     (new { value = "600", effectiveFrom = T0.AddDays(30), contractRef = "x", reason = "x" }, "effectiveFrom"),
                 })
        {
            var problem = await ProblemAsync(await PostAsync(op.Client, path, body, etag), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem.GetRawText()}");
        }
        await Unchanged();

        // Not this tenant's (or no such) entitlement: 404, nothing changed in either tenant.
        var (other, _, _) = await TenantAsync();
        await ProblemAsync(await PostAsync(op.Client, ReplacePath(other, id), good, etag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PostAsync(op.Client, ReplacePath(tenantId, Guid.NewGuid()), good, etag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PostAsync(op.Client, ReplacePath(Guid.NewGuid(), id), good, etag), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(0, await CountAsync(other));
        await Unchanged();

        // Impersonation and tenant users are refused.
        await ProblemAsync(await PostAsync(op.Client, path, good, etag, impersonate: tenantId), HttpStatusCode.Forbidden, Forbidden);
        var dealer = await DealerAsync(tenantId);
        await ProblemAsync(await PostAsync(dealer.Client, path, good, etag), HttpStatusCode.Forbidden, Forbidden);
        await Unchanged();

        // A period that has already ended cannot be replaced.
        var (pastId, pastTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key = EntitlementKeys.SmsIncluded, value = "true", effectiveFrom = Now.AddDays(-10), effectiveTo = Now.AddDays(-1), contractRef = "x", reason = "x" });
        var ended = await ProblemAsync(await PostAsync(op.Client, ReplacePath(tenantId, pastId),
            new { value = "false", effectiveFrom = Now.AddDays(-5), contractRef = "x", reason = "x" }, pastTag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(ended.GetProperty("errors").TryGetProperty("entitlementId", out _), ended.GetRawText());

        // A key the platform does not act on yet cannot be replaced away from its default (as for a grant).
        var (campaignId, campaignTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key = EntitlementKeys.SmsCampaignPerRooftop, value = "false", effectiveFrom = T0, contractRef = "x", reason = "x" });
        var notSupported = await ProblemAsync(await PostAsync(op.Client, ReplacePath(tenantId, campaignId),
            new { value = "true", effectiveFrom = T0.AddDays(1), contractRef = "x", reason = "x" }, campaignTag), HttpStatusCode.Conflict,
            "https://dealer-platform/errors/not-supported-yet");
        Assert.Equal("not-supported-yet", notSupported.GetProperty("reasonCode").GetString());
        Assert.Contains(EntitlementKeys.SmsCampaignPerRooftop, notSupported.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Null((await RowAsync(tenantId, campaignId)).EffectiveTo);
        Assert.Equal(3, await CountAsync(tenantId));
    }

    private static string IfMatchOf(byte[] rowVersion) => "\"" + Convert.ToBase64String(rowVersion) + "\"";

    private async Task<int> AuditCountAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantEntitlement'", ("@t", tenantId)))!;
    }

    /// <summary>Changes a row's version behind a context's back (as another writer would), without changing its terms or period.</summary>
    private async Task BumpVersionAsync(Guid tenantId, Guid id)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ScalarAsync(admin, "UPDATE platform.TenantEntitlement SET UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", ("@id", id));
    }

    private static string CancelPath(Guid tenantId, Guid id) => $"/ops/tenants/{tenantId}/entitlements/{id}/cancel";

    [Fact]
    public async Task Replace_refusal_rolls_back_to_before_the_end_in_a_callers_transaction_and_in_its_own()
    {
        var (tenantId, _, _) = await TenantAsync();
        const string key = EntitlementKeys.SmsNumbersPerRooftop;
        var id = Granted(await GrantAsync(tenantId, null, key, "2", T0, null));
        var version = (await RowAsync(tenantId, id)).RowVersion;

        // In the caller's transaction: the grant half is refused after the end half saved; the step rolls back to its savepoint.
        await using (var db = OpsDb(tenantId))
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var refused = await Entitlements.ReplaceAsync(db, id, "-1", T0.AddDays(5), "MSA-1", "Raised", new EntitlementPrecondition(version), default);
            Assert.Equal("value", Assert.IsType<EntitlementWriteResult.Invalid>(refused).Field);
            Assert.Null((await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == id)).EffectiveTo);
            Assert.Empty(db.ChangeTracker.Entries<TenantEntitlement>());
            await tx.CommitAsync();
        }
        Assert.Null((await RowAsync(tenantId, id)).EffectiveTo);
        Assert.Equal(1, await CountAsync(tenantId));

        // In its own transaction: refused, nothing saved; then accepted, both halves saved.
        await using (var db = OpsDb(tenantId))
            Assert.IsType<EntitlementWriteResult.Invalid>(
                await Entitlements.ReplaceAsync(db, id, "3", T0.AddDays(5), " ", "Raised", new EntitlementPrecondition(version), default));
        Assert.Null((await RowAsync(tenantId, id)).EffectiveTo);
        await using (var db = OpsDb(tenantId))
            Granted(await Entitlements.ReplaceAsync(db, id, "3", T0.AddDays(5), "MSA-1", "Raised", new EntitlementPrecondition(version), default));
        Assert.Equal(T0.AddDays(5), DateTime.SpecifyKind((await RowAsync(tenantId, id)).EffectiveTo!.Value, DateTimeKind.Utc));
        Assert.Equal("3", await GetAsync(tenantId, null, key, T0.AddDays(5)));
        Assert.Equal(2, await CountAsync(tenantId));
    }

    [Fact]
    public async Task Replace_granting_third_party_consent_schedules_the_kill_switch()
    {
        var (tenantId, _, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var (id, etag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key = EntitlementKeys.SmsAllowThirdPartyLeadConsent, value = "false", effectiveFrom = Now.AddDays(-5), contractRef = "MSA-1", reason = "Order" });

        async Task<int> PendingChecksAsync()
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
            return (int)(await Db.ScalarAsync(admin,
                "SELECT COUNT(*) FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = N'crm.consent.third_party_check' AND RefId = @t AND CompletedAt IS NULL",
                ("@t", tenantId)))!;
        }

        Assert.Equal(0, await PendingChecksAsync());
        await JsonAsync(await PostAsync(op.Client, ReplacePath(tenantId, id),
            new { value = "true", effectiveFrom = Now, contractRef = "MSA-2", reason = "Indemnity acknowledged" }, etag), HttpStatusCode.Created);
        Assert.Equal(1, await PendingChecksAsync());
    }

    [Fact]
    public async Task Cancel_after_replace_restores_the_earlier_period()
    {
        var (tenantId, a, b) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        // Group level, open-ended: replaced from T0, then the scheduled change is cancelled.
        const string key = EntitlementKeys.SmsMonthlyAllowance;
        var (groupId, groupTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key, value = "10000", effectiveFrom = Now.AddDays(-10), contractRef = "MSA-0400", reason = "Order" });
        var replaced = await PostAsync(op.Client, ReplacePath(tenantId, groupId),
            new { value = "15000", effectiveFrom = T0, contractRef = "MSA-0401", reason = "Renewal" }, groupTag);
        var scheduledId = (await JsonAsync(replaced, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.Equal("15000", await GetAsync(tenantId, a, key, T0));

        var response = await PostAsync(op.Client, CancelPath(tenantId, scheduledId), new { reason = "Renewal withdrawn" }, replaced.Headers.ETag!.Tag);
        var body = await JsonAsync(response, HttpStatusCode.OK);
        Assert.False(string.IsNullOrEmpty(response.Headers.ETag?.Tag));
        var cancelled = body.GetProperty("cancelled");
        Assert.Equal(scheduledId, cancelled.GetProperty("id").GetGuid());
        Assert.Equal(T0, cancelled.GetProperty("effectiveTo").GetDateTime().ToUniversalTime());
        var extended = body.GetProperty("extended");
        Assert.Equal(groupId, extended.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, extended.GetProperty("effectiveTo").ValueKind);
        Assert.Equal(("10000", "current"), (extended.GetProperty("value").GetString(), extended.GetProperty("state").GetString()));
        Assert.Null((await RowAsync(tenantId, groupId)).EffectiveTo);
        Assert.Equal("10000", await GetAsync(tenantId, a, key, T0.AddMilliseconds(-1)));
        Assert.Equal("10000", await GetAsync(tenantId, a, key, T0));
        Assert.Equal("10000", await GetAsync(tenantId, null, key, T0.AddYears(2)));

        // Audit: the end (Update, scheduled row) and the extension (Update, earlier row) with the reason, plus the linked Ops: rows.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
        {
            var rows = await Db.QueryAsync(admin,
                "SELECT EntityId, Action, ActorTier, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantEntitlement' AND Reason = N'Renewal withdrawn'",
                ("@t", tenantId));
            Assert.Equal(
                new HashSet<(Guid, string, string?, string?)>
                {
                    (scheduledId, "Update", "Operator", "Renewal withdrawn"), (groupId, "Update", "Operator", "Renewal withdrawn"),
                    (scheduledId, "Ops:EndEntitlement", "Operator", "Renewal withdrawn"), (groupId, "Ops:ExtendEntitlement", "Operator", "Renewal withdrawn"),
                },
                rows.Select(r => ((Guid)r[0]!, (string)r[1]!, (string?)r[2], (string?)r[3])).ToHashSet());
            var opsRows = rows.Where(r => ((string)r[1]!).StartsWith("Ops:", StringComparison.Ordinal)).ToList();
            Assert.All(opsRows, r => Assert.Contains(op.AccountId.ToString(), (string)r[4]!, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(scheduledId.ToString(), (string)opsRows.Single(r => (string)r[1]! == "Ops:ExtendEntitlement")[4]!, StringComparison.OrdinalIgnoreCase);
        }

        // Store level, with an end: the earlier period gets its end back.
        const string numbers = EntitlementKeys.SmsNumbersPerRooftop;
        var (storeId, storeTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { rooftopId = b, key = numbers, value = "3", effectiveFrom = Now.AddDays(-1), effectiveTo = T0.AddDays(30), contractRef = "MSA-0500", reason = "Add-on" });
        var storeReplaced = await PostAsync(op.Client, ReplacePath(tenantId, storeId),
            new { value = "4", effectiveFrom = T0.AddDays(10), contractRef = "MSA-0501", reason = "More" }, storeTag);
        var storeScheduled = (await JsonAsync(storeReplaced, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        // Decoys that also end exactly at the cancelled start: the group's period of the same key, the same store's period of another key,
        // an empty (cancelled) period of the same key and store, and another store's period of the same key. None may be extended.
        var start = T0.AddDays(10);
        var groupDecoy = Granted(await GrantAsync(tenantId, null, numbers, "2", Now.AddDays(-1), start));
        var keyDecoy = Granted(await GrantAsync(tenantId, b, EntitlementKeys.SmsSeparateSubaccount, "true", Now.AddDays(-1), start));
        var storeDecoy = Granted(await GrantAsync(tenantId, a, numbers, "5", Now.AddDays(-1), start));
        var emptyDecoy = await InsertRawAsync(tenantId, b, numbers, "9", start, start);
        var storeBody = await JsonAsync(await PostAsync(op.Client, CancelPath(tenantId, storeScheduled), new { reason = "Not wanted" }, storeReplaced.Headers.ETag!.Tag));
        Assert.Equal(storeId, storeBody.GetProperty("extended").GetProperty("id").GetGuid());
        Assert.Equal(T0.AddDays(30), storeBody.GetProperty("extended").GetProperty("effectiveTo").GetDateTime().ToUniversalTime());
        foreach (var decoy in new[] { groupDecoy, keyDecoy, storeDecoy, emptyDecoy })
            Assert.Equal(start, DateTime.SpecifyKind((await RowAsync(tenantId, decoy)).EffectiveTo!.Value, DateTimeKind.Utc));
        Assert.Equal(T0.AddDays(30), DateTime.SpecifyKind((await RowAsync(tenantId, storeId)).EffectiveTo!.Value, DateTimeKind.Utc));
        Assert.Equal("3", await GetAsync(tenantId, b, numbers, T0.AddDays(20)));
        Assert.Equal("1", await GetAsync(tenantId, b, numbers, T0.AddDays(30)));
        Assert.Equal("1", await GetAsync(tenantId, a, numbers, T0.AddDays(20)));
    }

    [Fact]
    public async Task Cancel_without_an_earlier_period_only_ends_it()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var (id, tag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key = EntitlementKeys.EmailIncluded, value = "true", effectiveFrom = T0.AddDays(60), contractRef = "MSA-0600", reason = "Later start" });
        var body = await JsonAsync(await PostAsync(op.Client, CancelPath(tenantId, id), new { reason = "Deal fell through" }, tag));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("extended").ValueKind);
        Assert.Equal(T0.AddDays(60), body.GetProperty("cancelled").GetProperty("effectiveTo").GetDateTime().ToUniversalTime());
        Assert.Equal("false", await GetAsync(tenantId, a, EntitlementKeys.EmailIncluded, T0.AddDays(61)));
        Assert.Equal(1, await CountAsync(tenantId));
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var ops = await Db.QueryAsync(admin,
            "SELECT EntityId, Action, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action IN (N'Ops:EndEntitlement', N'Ops:ExtendEntitlement')", ("@t", tenantId));
        var end = Assert.Single(ops);
        Assert.Equal((id, "Ops:EndEntitlement"), ((Guid)end[0]!, (string)end[1]!));
        Assert.Contains("\"Extended\":null", (string)end[2]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_refusals_change_nothing()
    {
        var (tenantId, _, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        const string key = EntitlementKeys.EmailMonthlyAllowance;
        var (currentId, currentTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key, value = "500", effectiveFrom = Now.AddDays(-1), effectiveTo = T0, contractRef = "MSA-0700", reason = "Order" });
        var (futureId, futureTag) = await GrantViaApiAsync(op.Client, tenantId,
            new { key, value = "900", effectiveFrom = T0, contractRef = "MSA-0701", reason = "Renewal" });
        var audits = await AuditCountAsync(tenantId);
        var path = CancelPath(tenantId, futureId);
        var good = new { reason = "Withdrawn" };

        async Task Unchanged()
        {
            Assert.Equal(T0, DateTime.SpecifyKind((await RowAsync(tenantId, currentId)).EffectiveTo!.Value, DateTimeKind.Utc));
            var future = await RowAsync(tenantId, futureId);
            Assert.Null(future.EffectiveTo);
            Assert.Equal(futureTag, IfMatchOf(future.RowVersion));
            Assert.Equal(2, await CountAsync(tenantId));
            Assert.Equal(audits, await AuditCountAsync(tenantId));
        }

        await ProblemAsync(await PostAsync(op.Client, path, good), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await PostAsync(op.Client, path, good, "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        await ProblemAsync(await PostAsync(op.Client, path, good, futureTag.Trim('"')), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        var noReason = await ProblemAsync(await PostAsync(op.Client, path, new { reason = " " }, futureTag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(noReason.GetProperty("errors").TryGetProperty("reason", out _), noReason.GetRawText());
        var started = await ProblemAsync(await PostAsync(op.Client, CancelPath(tenantId, currentId), good, currentTag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(started.GetProperty("errors").TryGetProperty("entitlementId", out _), started.GetRawText());
        var (other, _, _) = await TenantAsync();
        await ProblemAsync(await PostAsync(op.Client, CancelPath(other, futureId), good, futureTag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PostAsync(op.Client, CancelPath(tenantId, Guid.NewGuid()), good, futureTag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PostAsync(op.Client, path, good, futureTag, impersonate: tenantId), HttpStatusCode.Forbidden, Forbidden);
        var dealer = await DealerAsync(tenantId);
        await ProblemAsync(await PostAsync(dealer.Client, path, good, futureTag), HttpStatusCode.Forbidden, Forbidden);
        await Unchanged();

        // Once cancelled, it cannot be cancelled again.
        var done = await PostAsync(op.Client, path, good, futureTag);
        await JsonAsync(done, HttpStatusCode.OK);
        var again = await ProblemAsync(await PostAsync(op.Client, path, good, done.Headers.ETag!.Tag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(again.GetProperty("errors").TryGetProperty("entitlementId", out _), again.GetRawText());
    }

    [Fact]
    public async Task Cancel_conflict_on_the_earlier_period_rolls_everything_back()
    {
        var (tenantId, _, _) = await TenantAsync();
        const string key = EntitlementKeys.SmsMonthlyAllowance;
        var earlierId = Granted(await GrantAsync(tenantId, null, key, "1000", Now.AddDays(-10), null));
        Guid scheduledId;
        await using (var db = OpsDb(tenantId))
            scheduledId = Granted(await Entitlements.ReplaceAsync(db, earlierId, "2000", T0, "MSA-1", "Renewal",
                new EntitlementPrecondition((await RowAsync(tenantId, earlierId)).RowVersion), default));
        var audits = await AuditCountAsync(tenantId);

        async Task Unchanged()
        {
            Assert.Equal(T0, DateTime.SpecifyKind((await RowAsync(tenantId, earlierId)).EffectiveTo!.Value, DateTimeKind.Utc));
            Assert.Null((await RowAsync(tenantId, scheduledId)).EffectiveTo);
            Assert.Equal(audits, await AuditCountAsync(tenantId));
        }

        // The context read the earlier period before another writer changed it: the extension conflicts, and the end is undone too.
        await using (var db = OpsDb(tenantId))
        {
            await db.Set<TenantEntitlement>().SingleAsync(e => e.Id == earlierId);
            await BumpVersionAsync(tenantId, earlierId);
            audits = await AuditCountAsync(tenantId);
            var version = (await RowAsync(tenantId, scheduledId)).RowVersion;
            Assert.IsType<EntitlementWriteResult.PreconditionFailed>(await Entitlements.CancelScheduledAsync(db, scheduledId, "Withdrawn", new EntitlementPrecondition(version), default));
        }
        await Unchanged();

        // The same inside a caller's transaction: back to the savepoint, and the caller's transaction can still commit.
        await using (var db = OpsDb(tenantId))
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Set<TenantEntitlement>().SingleAsync(e => e.Id == earlierId);
            await BumpVersionAsync(tenantId, earlierId);
            audits = await AuditCountAsync(tenantId);
            var version = (await RowAsync(tenantId, scheduledId)).RowVersion;
            Assert.IsType<EntitlementWriteResult.PreconditionFailed>(await Entitlements.CancelScheduledAsync(db, scheduledId, "Withdrawn", new EntitlementPrecondition(version), default));
            Assert.Null((await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == scheduledId)).EffectiveTo);
            Assert.Empty(db.ChangeTracker.Entries<TenantEntitlement>());
            await tx.CommitAsync();
        }
        await Unchanged();
    }

    /// <summary>Inserts a period directly (admin login, no service rules): for data the service would never write.</summary>
    private async Task<Guid> InsertRawAsync(Guid tenantId, Guid? rooftopId, string key, string value, DateTime from, DateTime? to)
    {
        var id = Guid.NewGuid();
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ScalarAsync(admin,
            "INSERT platform.TenantEntitlement (Id, TenantId, RooftopId, [Key], Value, EffectiveFrom, EffectiveTo, ContractRef, Reason, CreatedAt, UpdatedAt) "
            + "VALUES (@id, @t, @r, @k, @v, @f, @to, N'RAW-1', N'Raw test row', SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@id", id), ("@t", tenantId), ("@r", (object?)rooftopId ?? DBNull.Value), ("@k", key), ("@v", value), ("@f", from), ("@to", (object?)to ?? DBNull.Value));
        return id;
    }

    [Fact]
    public async Task A_step_that_throws_in_a_callers_transaction_saves_nothing()
    {
        var (tenantId, _, _) = await TenantAsync();
        const string key = EntitlementKeys.EmailMonthlyAllowance;
        var earlierId = Granted(await GrantAsync(tenantId, null, key, "1000", Now.AddDays(-10), null));
        Guid scheduledId;
        await using (var db = OpsDb(tenantId))
            scheduledId = Granted(await Entitlements.ReplaceAsync(db, earlierId, "2000", T0, "MSA-1", "Renewal",
                new EntitlementPrecondition((await RowAsync(tenantId, earlierId)).RowVersion), default));
        // Corrupt data the service would never write: a second period ending at the same instant, so the cancel's read of "the period
        // before" throws after the end half has been saved.
        await InsertRawAsync(tenantId, null, key, "3000", Now.AddDays(-20), T0);
        var version = (await RowAsync(tenantId, scheduledId)).RowVersion;
        var audits = await AuditCountAsync(tenantId);

        await using (var db = OpsDb(tenantId))
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Entitlements.CancelScheduledAsync(db, scheduledId, "Withdrawn", new EntitlementPrecondition(version), default));
            Assert.Null((await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == scheduledId)).EffectiveTo);
            Assert.Empty(db.ChangeTracker.Entries<TenantEntitlement>());
            await tx.CommitAsync();
        }
        Assert.Null((await RowAsync(tenantId, scheduledId)).EffectiveTo);
        Assert.Equal(version, (await RowAsync(tenantId, scheduledId)).RowVersion);
        Assert.Equal(audits, await AuditCountAsync(tenantId));
    }

    [Fact]
    public async Task A_step_refuses_a_context_with_pending_changes()
    {
        var (tenantId, _, _) = await TenantAsync();
        var id = Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsNumbersPerRooftop, "2", T0, null));
        var other = Granted(await GrantAsync(tenantId, null, EntitlementKeys.SmsIncluded, "true", T0, null));
        var version = (await RowAsync(tenantId, id)).RowVersion;
        await using (var db = OpsDb(tenantId))
        {
            // An unrelated pending change: the step would flush it, and a rollback would lose it.
            (await db.Set<TenantEntitlement>().SingleAsync(e => e.Id == other)).EffectiveTo = T0.AddDays(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Entitlements.ReplaceAsync(db, id, "3", T0.AddDays(5), "MSA-1", "Raised", new EntitlementPrecondition(version), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Entitlements.CancelScheduledAsync(db, id, "Withdrawn", new EntitlementPrecondition(version), default));
        }
        Assert.Null((await RowAsync(tenantId, id)).EffectiveTo);
        Assert.Null((await RowAsync(tenantId, other)).EffectiveTo);
        Assert.Equal(2, await CountAsync(tenantId));
    }
}
