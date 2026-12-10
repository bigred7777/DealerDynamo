using System.Net;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// Plan 5 Task 11: <c>GET /ops/tenants/{id}/usage?rooftopId=</c>. Each entry is <c>{rooftopId, usage}</c>, where <c>usage</c> is exactly what
/// <c>GET /api/admin/usage?rooftopId=</c> returns for that rooftop (the same projection): with <c>rooftopId</c>, one entry; without, the
/// tenant-level entry (<c>rooftopId: null</c>) then one per rooftop. Read in the tenant's own context on the platform login; writes nothing.
/// </summary>
[Collection("platform")]
public sealed class OpsUsageEndpointTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task GrantAsync(Guid tenantId, string key, string value = "true")
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT-USAGE", "test grant reason", default));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task Usage_per_rooftop_matches_meter()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "OpsUsage");
        var (otherTenant, otherRooftop, _) = await CrmTestData.TenantAsync(Sql, "OpsUsageOther");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = SettingKeys.TimeZone, Value = "Eastern Standard Time" });
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = b, Key = SettingKeys.TimeZone, Value = "Pacific Standard Time" });
            await db.SaveChangesAsync();
        }
        await GrantAsync(tenantId, EntitlementKeys.SmsIncluded);
        await GrantAsync(tenantId, EntitlementKeys.SmsMonthlyAllowance, "100");
        await GrantAsync(tenantId, EntitlementKeys.EmailIncluded);
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        await GrantAsync(tenantId, EntitlementKeys.EmailMonthlyAllowance, "50");

        var meter = _api.Services.GetRequiredService<UsageMeter>();
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var periodA = await meter.PeriodStartAsync(tenantId, a, now, default);
        var periodB = await meter.PeriodStartAsync(tenantId, b, now, default);
        var alerted = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = a, Channel = ProviderChannel.Sms, PeriodStart = periodA, Units = 85, Alerted80At = alerted });
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = b, Channel = ProviderChannel.Email, PeriodStart = periodB, Units = 7 });
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = null, Channel = ProviderChannel.Sms, PeriodStart = await meter.PeriodStartAsync(tenantId, null, now, default), Units = 3 });
            // A previous period's row is not this period's usage.
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = a, Channel = ProviderChannel.Email, PeriodStart = periodA.AddMonths(-1), Units = 999 });
            await db.SaveChangesAsync();
        }
        await using (var db = TenantScope.Create(Sql, otherTenant))
        {
            db.Add(new MessageUsage { TenantId = otherTenant, RooftopId = otherRooftop, Channel = ProviderChannel.Sms, PeriodStart = periodA, Units = 555 });
            await db.SaveChangesAsync();
        }

        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var all = (await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/usage"))).EnumerateArray().ToList();
        Assert.Equal(3, all.Count);
        Assert.Equal(JsonValueKind.Null, all[0].GetProperty("rooftopId").ValueKind);
        Assert.Equal(new[] { a, b }.Order(), all.Skip(1).Select(e => e.GetProperty("rooftopId").GetGuid()).Order());
        Assert.All(all, e => Assert.Equal(["rooftopId", "usage"], e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));

        // Every figure matches the meter (units this period, in the rooftop's own zone) and the admin projection's shape.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var entry in all)
            {
                Guid? rooftop = entry.GetProperty("rooftopId").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("rooftopId").GetGuid();
                var usage = entry.GetProperty("usage").EnumerateArray().ToDictionary(u => u.GetProperty("channel").GetString()!);
                Assert.Equal(["Email", "Sms"], usage.Keys.Order(StringComparer.Ordinal));
                foreach (var (name, channel) in new[] { ("Sms", ProviderChannel.Sms), ("Email", ProviderChannel.Email) })
                {
                    var u = usage[name];
                    Assert.Equal(["allowance", "blocksAtAllowance", "channel", "crossed100At", "crossed80At", "periodStart", "units", "unlimited"],
                        u.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                    Assert.Equal(await meter.UnitsAsync(db, tenantId, rooftop, channel, now, default), u.GetProperty("units").GetInt32());
                    Assert.Equal((await meter.PeriodStartAsync(tenantId, rooftop, now, default)).ToString("yyyy-MM-dd"), u.GetProperty("periodStart").GetString());
                }
            }
        }

        var byRooftop = all.Skip(1).ToDictionary(e => e.GetProperty("rooftopId").GetGuid(), e => e.GetProperty("usage").EnumerateArray()
            .ToDictionary(u => u.GetProperty("channel").GetString()!));
        Assert.Equal((85, 100, true), (byRooftop[a]["Sms"].GetProperty("units").GetInt32(), byRooftop[a]["Sms"].GetProperty("allowance").GetInt32(),
            byRooftop[a]["Sms"].GetProperty("blocksAtAllowance").GetBoolean()));
        Assert.Equal(JsonValueKind.String, byRooftop[a]["Sms"].GetProperty("crossed80At").ValueKind);
        Assert.Equal(0, byRooftop[a]["Email"].GetProperty("units").GetInt32());
        // Dealer-owned email never blocks at the allowance.
        Assert.Equal((7, 50, false), (byRooftop[b]["Email"].GetProperty("units").GetInt32(), byRooftop[b]["Email"].GetProperty("allowance").GetInt32(),
            byRooftop[b]["Email"].GetProperty("blocksAtAllowance").GetBoolean()));
        Assert.Equal(3, all[0].GetProperty("usage").EnumerateArray().Single(u => u.GetProperty("channel").GetString() == "Sms").GetProperty("units").GetInt32());

        // One rooftop: one entry, the same as in the full list; and the same as the dealer's own /api/admin/usage for that rooftop.
        var one = (await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/usage?rooftopId={b}"))).EnumerateArray().ToList();
        var single = Assert.Single(one);
        Assert.Equal(b, single.GetProperty("rooftopId").GetGuid());
        Assert.Equal(all.Single(e => e.GetProperty("rooftopId").ValueKind != JsonValueKind.Null && e.GetProperty("rooftopId").GetGuid() == b).GetRawText(), single.GetRawText());

        var admin = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: "Uma Admin");
        await CrmTestData.GrantAsync(Sql, tenantId, admin.UserId, ReferenceData.RoleTemplates.Single(t => t.Code == "GroupAdmin").Permissions, a, b);
        var dealerView = await JsonAsync(await admin.Client.GetAsync($"/api/admin/usage?rooftopId={b}"));
        Assert.Equal(dealerView.GetRawText(), single.GetProperty("usage").GetRawText());

        // A rooftop of another tenant, an unknown rooftop, an unknown tenant: 404.
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/usage?rooftopId={otherRooftop}"), HttpStatusCode.NotFound);
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/usage?rooftopId={Guid.NewGuid()}"), HttpStatusCode.NotFound);
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{Guid.NewGuid()}/usage"), HttpStatusCode.NotFound);

        // A suspended tenant's usage is still readable by staff.
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        Assert.Equal(3, (await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/usage"))).GetArrayLength());
    }
}
