using System.Net;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// Plan 5 Task 11 (ruling R11): the per-tenant summary of the staff dealer list (<c>GET /ops/tenants</c>) and of <c>GET /ops/tenants/{id}</c>.
/// Each listed tenant's figures (rooftop count; per channel <c>{rooftops, liveRooftops, dealerOwned}</c>) are read inside THAT tenant's own
/// context on the platform login: liveness per <see cref="IChannelLiveStatus"/> (the sending gate's answer), dealer-owned per the shared
/// <see cref="ProviderConnectionService"/> rules. One tenant's summary failing leaves its row with <c>summaryAvailable: false</c>. The search,
/// filter and paging of the list are covered in <c>DealerPlatform.Platform.Tests/Api/OpsTenantListTests.cs</c>.
/// </summary>
[Collection("platform")]
public sealed class OpsTenantSummaryTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        await _api.DisposeAsync();
    }

    private static string Prefix() => "Sum" + Guid.NewGuid().ToString("N")[..10];

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    /// <summary>A tenant named "{prefix} {random}" with two rooftops.</summary>
    private Task<(Guid TenantId, Guid A, Guid B)> TenantAsync(string prefix) => CrmTestData.TenantAsync(Sql, prefix);

    private async Task GrantAsync(Guid tenantId, string key, string value = "true")
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT-SUMMARY", "test grant reason", default));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<Dictionary<Guid, JsonElement>> ListAsync(HttpClient client, string prefix, int expectedTotal)
    {
        var page = await JsonAsync(await client.GetAsync($"/ops/tenants?search={prefix}&includeClosed=true"));
        Assert.Equal(expectedTotal, page.GetProperty("total").GetInt32());
        return page.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid());
    }

    private static (int Rooftops, int Live, bool DealerOwned) Channel(JsonElement row, string channel)
    {
        var c = row.GetProperty(channel);
        Assert.Equal(["dealerOwned", "liveRooftops", "rooftops"], c.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return (c.GetProperty("rooftops").GetInt32(), c.GetProperty("liveRooftops").GetInt32(), c.GetProperty("dealerOwned").GetBoolean());
    }

    private static readonly string[] RowNames =
        ["createdAt", "email", "id", "name", "rooftopCount", "sms", "status", "summaryAvailable", "trialEndsAt"];

    [Fact]
    public async Task List_reports_channel_live_and_dealer_owned()
    {
        var prefix = Prefix();
        // Live SMS at one rooftop of two (the group's brand and rooftop a's own track), managed email live everywhere; SMS dealer-owned.
        var (live, a, b) = await TenantAsync(prefix);
        await CrmTestData.EnableMessagingAsync(Sql, live, [a], ContactChannel.Sms, ContactChannel.Email);
        await GrantAsync(live, EntitlementKeys.SmsDealerOwnedAccount);
        // Nothing onboarded.
        var (idle, _, _) = await TenantAsync(prefix);
        // Suspended, email dealer-owned (by entitlement, no connection yet), the group's email track Done: dealer-owned email is not live
        // without the adopted connect steps, the test send and the sign-off. Suspended tenants are still listed and summarised.
        var (suspended, s1, _) = await TenantAsync(prefix);
        await CrmTestData.EnableMessagingAsync(Sql, suspended, [s1], ContactChannel.Email);
        await GrantAsync(suspended, EntitlementKeys.EmailDealerOwnedAccount);
        await CrmTestData.SetTenantStatusAsync(Sql, suspended, TenantStatus.Suspended);

        async Task<int> AuditRowsAsync()
        {
            var count = 0;
            foreach (var t in new[] { live, idle, suspended })
            {
                await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
                count += (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t", ("@t", t)))!;
            }
            return count;
        }
        var auditBefore = await AuditRowsAsync();

        var op = await OperatorAsync();
        var rows = await ListAsync(op.Client, prefix, 3);
        Assert.All(rows.Values, r => Assert.Equal(RowNames, r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.All(rows.Values, r => Assert.True(r.GetProperty("summaryAvailable").GetBoolean()));
        Assert.All(rows.Values, r => Assert.Equal(2, r.GetProperty("rooftopCount").GetInt32()));

        Assert.Equal((2, 1, true), Channel(rows[live], "sms"));
        Assert.Equal((2, 2, false), Channel(rows[live], "email"));
        Assert.Equal((2, 0, false), Channel(rows[idle], "sms"));
        Assert.Equal((2, 0, false), Channel(rows[idle], "email"));
        Assert.Equal("Suspended", rows[suspended].GetProperty("status").GetString());
        Assert.Equal((2, 0, false), Channel(rows[suspended], "sms"));
        Assert.Equal((2, 0, true), Channel(rows[suspended], "email"));

        // The figures are the sending gate's: the same answers as IChannelLiveStatus.IsLiveAsync rooftop by rooftop.
        var gate = _api.Services.GetRequiredService<IChannelLiveStatus>();
        await using (var db = TenantScope.Create(Sql, live))
        {
            Assert.True(await gate.IsLiveAsync(db, live, a, ContactChannel.Sms, default));
            var byRooftop = await gate.LiveRooftopsAsync(db, live, [a, b], default);
            Assert.Equal([a], byRooftop.Sms);
            Assert.Equal(2, byRooftop.Email.Count);
        }

        // No GET writes: the list (and the detail) leave no audit row in any of the tenants.
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{live}"));
        Assert.Equal(auditBefore, await AuditRowsAsync());
    }

    [Fact]
    public async Task List_reads_other_tenants_data_only_in_their_own_context()
    {
        var prefix = Prefix();
        var (tenantA, a1, a2) = await TenantAsync(prefix);
        var (tenantB, _, _) = await TenantAsync(prefix);
        // A: SMS live at both rooftops, no email. B: managed email live (the group's track), no SMS, SMS dealer-owned, and a third rooftop.
        await CrmTestData.EnableMessagingAsync(Sql, tenantA, [a1, a2], ContactChannel.Sms);
        await CrmTestData.EnableMessagingAsync(Sql, tenantB, [], ContactChannel.Email);
        await GrantAsync(tenantB, EntitlementKeys.SmsDealerOwnedAccount);
        await using (var db = TenantScope.Create(Sql, tenantB))
        {
            var c = Guid.NewGuid();
            db.Add(new Rooftop { Id = c, TenantId = tenantB, Name = "Third", DealerCode = "D-" + c.ToString("N")[..8] });
            await db.SaveChangesAsync();
        }

        var op = await OperatorAsync();
        var rows = await ListAsync(op.Client, prefix, 2);
        Assert.Equal(2, rows[tenantA].GetProperty("rooftopCount").GetInt32());
        Assert.Equal((2, 2, false), Channel(rows[tenantA], "sms"));
        Assert.Equal((2, 0, false), Channel(rows[tenantA], "email"));
        Assert.Equal(3, rows[tenantB].GetProperty("rooftopCount").GetInt32());
        Assert.Equal((3, 0, true), Channel(rows[tenantB], "sms"));
        Assert.Equal((3, 3, false), Channel(rows[tenantB], "email"));

        // Guard: no cross-tenant path. The App login pinned to tenant A sees none of tenant B's rows in the tables the summary reads (and
        // sees B's rows when pinned to B, so the zero is RLS, not an empty table).
        const string tables = """
            SELECT (SELECT COUNT(*) FROM platform.Rooftop WHERE TenantId = @t)
                 + (SELECT COUNT(*) FROM integration.MessagingOnboarding WHERE TenantId = @t)
                 + (SELECT COUNT(*) FROM integration.ProviderConnection WHERE TenantId = @t)
                 + (SELECT COUNT(*) FROM platform.TenantEntitlement WHERE TenantId = @t)
                 + (SELECT COUNT(*) FROM crm.MessageUsage WHERE TenantId = @t)
                 + (SELECT COUNT(*) FROM platform.TenantSetting WHERE TenantId = @t)
            """;
        await using (var asA = await Db.OpenAsync(Sql.AppConnectionString, tenantA))
            Assert.Equal(0, (int)(await Db.ScalarAsync(asA, tables, ("@t", tenantB)))!);
        await using (var asB = await Db.OpenAsync(Sql.AppConnectionString, tenantB))
            Assert.True((int)(await Db.ScalarAsync(asB, tables, ("@t", tenantB)))! > 3);
        // The platform login pinned to A is held to A as well.
        await using (var platformAsA = await Db.OpenAsync(Sql.PlatformConnectionString, tenantA))
            Assert.Equal(0, (int)(await Db.ScalarAsync(platformAsA, tables, ("@t", tenantB)))!);
    }

    /// <summary>The real live check, except that it throws for one tenant.</summary>
    private sealed class FailingFor(Guid tenantId, TimeProvider time) : IChannelLiveStatus
    {
        private readonly ChannelLiveStatus _inner = new(time);

        private void Check(Guid t)
        {
            if (t == tenantId)
                throw new InvalidOperationException("Simulated failure reading the onboarding rows.");
        }

        public Task<bool> IsLiveAsync(PlatformDbContext db, Guid t, Guid rooftopId, ContactChannel channel, CancellationToken ct)
        {
            Check(t);
            return _inner.IsLiveAsync(db, t, rooftopId, channel, ct);
        }

        public Task<ChannelLiveRooftops> LiveRooftopsAsync(PlatformDbContext db, Guid t, IReadOnlyCollection<Guid> rooftopIds, CancellationToken ct)
        {
            Check(t);
            return _inner.LiveRooftopsAsync(db, t, rooftopIds, ct);
        }

        public Task<bool> IsOnboardingTestSendAsync(PlatformDbContext db, Guid t, Guid rooftopId, Guid messageId, CancellationToken ct) =>
            _inner.IsOnboardingTestSendAsync(db, t, rooftopId, messageId, ct);

        public Task<bool> IsOnboardingEmailTestSendAsync(PlatformDbContext db, Guid t, Guid messageId, CancellationToken ct) =>
            _inner.IsOnboardingEmailTestSendAsync(db, t, messageId, ct);
    }

    [Fact]
    public async Task Summary_failure_for_one_tenant_does_not_fail_the_page()
    {
        var prefix = Prefix();
        var (good, g1, g2) = await TenantAsync(prefix);
        await CrmTestData.EnableMessagingAsync(Sql, good, [g1, g2], ContactChannel.Sms);
        var (bad, _, _) = await TenantAsync(prefix);

        var app = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IChannelLiveStatus>(new FailingFor(bad, _api.Time))));
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);

        var rows = await ListAsync(op.Client, prefix, 2);
        Assert.True(rows[good].GetProperty("summaryAvailable").GetBoolean());
        Assert.Equal((2, 2, false), Channel(rows[good], "sms"));

        var failed = rows[bad];
        Assert.False(failed.GetProperty("summaryAvailable").GetBoolean());
        Assert.Equal("Active", failed.GetProperty("status").GetString());
        Assert.StartsWith(prefix, failed.GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("rooftopCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("sms").ValueKind);
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("email").ValueKind);

        // Logged with the tenant id and the exception type only: never the message, the search text or a tenant name.
        var logged = Assert.Single(_api.Logs.Entries, e => e.Level == LogLevel.Warning && e.AllText.Contains(bad.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(nameof(InvalidOperationException), logged.AllText, StringComparison.Ordinal);
        Assert.Null(logged.Exception);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("Simulated failure", StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(prefix, StringComparison.Ordinal));

        // The detail of the failing tenant answers too, with its rooftops.
        var detail = await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{bad}"));
        Assert.False(detail.GetProperty("summaryAvailable").GetBoolean());
        Assert.Equal(2, detail.GetProperty("rooftops").GetArrayLength());
    }

    [Fact]
    public async Task Detail_returns_summary_and_rooftops()
    {
        var prefix = Prefix();
        var (t, a, b) = await TenantAsync(prefix);
        await CrmTestData.EnableMessagingAsync(Sql, t, [a], ContactChannel.Sms);
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new TenantSetting { TenantId = t, Key = SettingKeys.TimeZone, Value = "Eastern Standard Time" });
            db.Add(new TenantSetting { TenantId = t, RooftopId = b, Key = SettingKeys.TimeZone, Value = "Pacific Standard Time" });
            await db.SaveChangesAsync();
        }
        await CrmTestData.SetTenantStatusAsync(Sql, t, TenantStatus.Closed);

        var op = await OperatorAsync();
        var detail = await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{t}"));
        Assert.Equal(RowNames.Append("rooftops").Append("pendingAdministrators").Order(StringComparer.Ordinal), detail.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(t, detail.GetProperty("id").GetGuid());
        Assert.Equal("Closed", detail.GetProperty("status").GetString());
        Assert.True(detail.GetProperty("summaryAvailable").GetBoolean());
        Assert.Equal((2, 1, false), Channel(detail, "sms"));
        var rooftops = detail.GetProperty("rooftops").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetGuid());
        Assert.Equal(2, rooftops.Count);
        Assert.All(rooftops.Values, r => Assert.Equal(["id", "name", "timeZone"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.Equal("Eastern Standard Time", rooftops[a].GetProperty("timeZone").GetString());
        Assert.Equal("Pacific Standard Time", rooftops[b].GetProperty("timeZone").GetString());
        Assert.Equal("Second", rooftops[b].GetProperty("name").GetString());

        // The detail row equals the list row (same summary).
        var listed = (await ListAsync(op.Client, prefix, 1))[t];
        foreach (var name in RowNames)
            Assert.Equal(listed.GetProperty(name).GetRawText(), detail.GetProperty(name).GetRawText());

        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{Guid.NewGuid()}"), HttpStatusCode.NotFound);
    }
}
