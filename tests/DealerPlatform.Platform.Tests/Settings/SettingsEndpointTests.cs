using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Settings;

/// <summary>Plan 4 Task 3: <c>/api/settings</c> (Dealer tier) and <c>/ops/tenants/{id}/settings</c> (Operator tier).</summary>
[Collection("platform")]
public sealed class SettingsEndpointTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private static readonly string[] Configure = ["crm.configure"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync()
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(Sql, "SettingsApi " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        db.Add(new TenantSetting { TenantId = tenantId, Key = SettingKeys.TimeZone, Value = "Eastern Standard Time" });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    /// <summary>A signed-in user holding crm.configure at <paramref name="rooftops"/>.</summary>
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

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string path, object body, string? ifMatch = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) };
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        return client.SendAsync(request);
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

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
    }

    private static JsonElement Item(JsonElement list, string key) => list.EnumerateArray().Single(e => e.GetProperty("key").GetString() == key);

    /// <summary>
    /// The entity-change audit rows (not <c>Ops:</c> actions) written through the settings service: those with an actor tier (the
    /// fixture's seeded TimeZone row, written directly, has none).
    /// </summary>
    private async Task<List<(string? ActorTier, string? Reason, string Action, string? AfterJson)>> AuditAsync(Guid tenantId, string entityType)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT ActorTier, Reason, Action, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND EntityType = @e AND ActorTier IS NOT NULL AND Action NOT LIKE N'Ops:%' ORDER BY At, Id",
            ("@t", tenantId), ("@e", entityType));
        return rows.Select(r => ((string?)r[0], (string?)r[1], (string)r[2]!, (string?)r[3])).ToList();
    }

    [Fact]
    public async Task Dealer_cannot_write_operator_setting()
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);

        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.CampaignAudienceScope}", new { value = "Group" }), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.TimeZone}", new { rooftopId = a, value = "Pacific Standard Time" }), HttpStatusCode.Forbidden, Forbidden);

        // The list says so too.
        var list = await JsonAsync(await dealer.Client.GetAsync($"/api/settings?rooftopId={a}"));
        Assert.False(Item(list, SettingKeys.CampaignAudienceScope).GetProperty("editable").GetBoolean());
        Assert.True(Item(list, SettingKeys.QuietHoursStart).GetProperty("editable").GetBoolean());
        Assert.Equal("Eastern Standard Time", Item(list, SettingKeys.TimeZone).GetProperty("value").GetString());
        Assert.Equal("tenant", Item(list, SettingKeys.TimeZone).GetProperty("source").GetString());

        // A Dealer key is writable, without If-Match on create; the GET then shows it with its row version.
        var created = await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "Main Street Motors" });
        await ExpectAsync(created, HttpStatusCode.NoContent);
        var etag = created.Headers.ETag?.Tag;
        Assert.NotNull(etag);
        list = await JsonAsync(await dealer.Client.GetAsync($"/api/settings?rooftopId={a}"));
        var sender = Item(list, SettingKeys.SmsSenderName);
        Assert.Equal(("Main Street Motors", "rooftop"), (sender.GetProperty("value").GetString(), sender.GetProperty("source").GetString()));
        Assert.Equal(etag, "\"" + sender.GetProperty("rowVersion").GetString() + "\"");

        // Updates need If-Match: 428 without it, 412 with a stale one.
        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "MSM" }), HttpStatusCode.PreconditionRequired);
        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "MSM" }, "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed);
        var updated = await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "MSM" }, etag);
        await ExpectAsync(updated, HttpStatusCode.NoContent);
        Assert.NotEqual(etag, updated.Headers.ETag?.Tag);
        Assert.Equal("MSM", Item(await JsonAsync(await dealer.Client.GetAsync($"/api/settings?rooftopId={a}")), SettingKeys.SmsSenderName).GetProperty("value").GetString());

        // Scope mismatch is 400 both ways.
        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.EmailSenderDisplayName}", new { value = "Main Street" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.SmsCampaignRatePerMinute}", new { value = "60" }), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Dealer_rooftop_scope_is_enforced()
    {
        var (tenantId, a, b) = await TenantAsync();
        var partial = await DealerAsync(tenantId, a);

        // A rooftop outside crm.configure scope is 404, for reads and writes.
        await ProblemAsync(await partial.Client.GetAsync($"/api/settings?rooftopId={b}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PutAsync(partial.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = b, value = "B" }), HttpStatusCode.NotFound, NotFound);

        // Tenant-wide values apply at every rooftop: writing one needs crm.configure at all of them.
        await ProblemAsync(await PutAsync(partial.Client, $"/api/settings/{SettingKeys.QuietHoursStart}", new { value = "09:00" }), HttpStatusCode.Forbidden, Forbidden);
        await ExpectAsync(await PutAsync(partial.Client, $"/api/settings/{SettingKeys.QuietHoursStart}", new { rooftopId = a, value = "09:00" }), HttpStatusCode.NoContent);
        await JsonAsync(await partial.Client.GetAsync("/api/settings"));

        // Without crm.configure: 403.
        var nobody = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await ProblemAsync(await nobody.Client.GetAsync("/api/settings"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Unknown_key_rejected_400()
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);
        await ProblemAsync(await PutAsync(dealer.Client, "/api/settings/NoSuchKey", new { value = "1" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await PutAsync(dealer.Client, "/api/settings/sms.apiKey", new { rooftopId = a, value = "1" }), HttpStatusCode.BadRequest, ValidationFailed);

        var op = await OperatorAsync();
        await ProblemAsync(await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/NoSuchKey", new { value = "1", reason = "ticket 1" }), HttpStatusCode.BadRequest, ValidationFailed);

        // Unknown enum values too (the Plan 3 note that they could not be rejected).
        await ProblemAsync(await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.CampaignAudienceScope}", new { value = "Everyone", reason = "ticket 1" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Empty(await AuditAsync(tenantId, nameof(TenantSetting)));
    }

    [Fact]
    public async Task Operator_write_requires_reason()
    {
        var (tenantId, _, _) = await TenantAsync();
        var op = await OperatorAsync();
        var path = $"/ops/tenants/{tenantId}/settings/{SettingKeys.CampaignAudienceScope}";

        var missing = await ProblemAsync(await PutAsync(op.Client, path, new { value = "Group" }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Contains("reason", missing.GetRawText(), StringComparison.OrdinalIgnoreCase);
        await ProblemAsync(await PutAsync(op.Client, path, new { value = "Group", reason = "   " }), HttpStatusCode.BadRequest, ValidationFailed);
        await ExpectAsync(await PutAsync(op.Client, path, new { value = "Group", reason = "Signed group addendum" }), HttpStatusCode.NoContent);

        // A reason over 500 characters is reported under errors.reason.
        var tooLong = await ProblemAsync(await PutAsync(op.Client, path, new { value = "OwnStores", reason = new string('r', 501) }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(tooLong.GetProperty("errors").TryGetProperty("reason", out _), tooLong.GetRawText());
        Assert.False(tooLong.GetProperty("errors").TryGetProperty("value", out _), tooLong.GetRawText());

        // Unknown tenant: 404.
        await ProblemAsync(await PutAsync(op.Client, $"/ops/tenants/{Guid.NewGuid()}/settings/{SettingKeys.CampaignAudienceScope}", new { value = "Group", reason = "x" }),
            HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task Audit_records_tier_and_reason()
    {
        var (tenantId, a, b) = await TenantAsync();
        var op = await OperatorAsync();
        var dealer = await DealerAsync(tenantId, a, b);

        // Operator: the TenantSetting Insert row carries the tier and reason; the Ops: row names the operator.
        var path = $"/ops/tenants/{tenantId}/settings/{SettingKeys.CampaignAudienceScope}";
        var created = await PutAsync(op.Client, path, new { value = "Group", reason = "Signed group addendum" });
        await ExpectAsync(created, HttpStatusCode.NoContent);

        // The operator's view shows the value and that the operator may edit it.
        var list = await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings"));
        var scope = Item(list, SettingKeys.CampaignAudienceScope);
        Assert.Equal(("Group", "tenant", true), (scope.GetProperty("value").GetString(), scope.GetProperty("source").GetString(), scope.GetProperty("editable").GetBoolean()));

        // Ops updates need If-Match too.
        await ProblemAsync(await PutAsync(op.Client, path, new { value = "OwnStores", reason = "Addendum ended" }), HttpStatusCode.PreconditionRequired);
        await ExpectAsync(await PutAsync(op.Client, path, new { value = "OwnStores", reason = "Addendum ended" }, created.Headers.ETag!.Tag), HttpStatusCode.NoContent);

        // Dealer: tier Dealer, no reason.
        await ExpectAsync(await PutAsync(dealer.Client, $"/api/settings/{SettingKeys.PostalAddress}", new { value = "1 Main St, Springfield" }), HttpStatusCode.NoContent);

        var rows = await AuditAsync(tenantId, nameof(TenantSetting));
        Assert.Equal(3, rows.Count);
        Assert.Equal(("Operator", "Signed group addendum", "Insert"), (rows[0].ActorTier, rows[0].Reason, rows[0].Action));
        Assert.Equal(("Operator", "Addendum ended", "Update"), (rows[1].ActorTier, rows[1].Reason, rows[1].Action));
        Assert.Equal(("Dealer", (string?)null, "Insert"), (rows[2].ActorTier, rows[2].Reason, rows[2].Action));
        Assert.Contains("OwnStores", rows[1].AfterJson, StringComparison.Ordinal);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var opsRows = await Db.QueryAsync(admin, "SELECT ActorTier, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:SetSetting' ORDER BY At, Id", ("@t", tenantId));
        Assert.Equal(2, opsRows.Count);
        Assert.Equal(("Operator", "Signed group addendum"), ((string?)opsRows[0][0], (string?)opsRows[0][1]));
        Assert.Contains(op.AccountId.ToString(), (string)opsRows[0][2]!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Impersonating_operator_is_refused()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();

        // The ops settings surface refuses the impersonation header outright.
        await ProblemAsync(await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.CampaignAudienceScope}",
            new { value = "Group", reason = "x" }, impersonate: tenantId), HttpStatusCode.Forbidden, Forbidden);
        var get = new HttpRequestMessage(HttpMethod.Get, $"/ops/tenants/{tenantId}/settings");
        get.Headers.Add("X-Impersonate-Tenant", tenantId.ToString());
        await ProblemAsync(await op.Client.SendAsync(get), HttpStatusCode.Forbidden, Forbidden);

        // Writing as the dealer while impersonating is refused too (impersonation is read-only).
        await ProblemAsync(await PutAsync(op.Client, $"/api/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "x" }, impersonate: tenantId),
            HttpStatusCode.Forbidden, Forbidden);
        Assert.Empty(await AuditAsync(tenantId, nameof(TenantSetting)));
    }
}
