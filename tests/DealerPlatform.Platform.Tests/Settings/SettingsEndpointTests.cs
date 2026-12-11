using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Settings;

/// <summary>
/// Plan 4 Task 3: <c>/api/settings</c> (Dealer tier) and <c>/ops/tenants/{id}/settings</c> (Operator tier); staff console Task 12: clearing a
/// store's value (<c>DELETE /ops/tenants/{id}/settings/{key}?rooftopId=&amp;reason=</c>); Plan 7 Task 1: a dealer's own clear of a store's value
/// (<c>DELETE /api/settings/{key}?rooftopId=</c>), never under impersonation.
/// </summary>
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

    private static Task<HttpResponseMessage> ClearAsync(HttpClient client, Guid tenantId, string key, Guid? rooftopId, string? reason, string? ifMatch,
        Guid? impersonate = null)
    {
        var query = new List<string>();
        if (rooftopId is { } r)
            query.Add($"rooftopId={r}");
        if (reason is not null)
            query.Add($"reason={Uri.EscapeDataString(reason)}");
        var path = $"/ops/tenants/{tenantId}/settings/{key}" + (query.Count == 0 ? "" : "?" + string.Join("&", query));
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        return client.SendAsync(request);
    }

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

    [Fact]
    public async Task Operator_clears_a_store_value_back_to_the_group_value()
    {
        var (tenantId, a, b) = await TenantAsync();
        var op = await OperatorAsync();
        var path = $"/ops/tenants/{tenantId}/settings/{SettingKeys.SmsSenderName}";
        await ExpectAsync(await PutAsync(op.Client, path, new { value = "Group Motors", reason = "ticket 1" }), HttpStatusCode.NoContent);
        var created = await PutAsync(op.Client, path, new { rooftopId = a, value = "Store A Motors", reason = "ticket 2" });
        await ExpectAsync(created, HttpStatusCode.NoContent);
        var etag = created.Headers.ETag!.Tag;
        await ExpectAsync(await PutAsync(op.Client, path, new { rooftopId = b, value = "Store B Motors", reason = "ticket 3" }), HttpStatusCode.NoContent);

        // If-Match is required (428), and must be current (412); a reason is required (400 errors.reason).
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "ticket 4", null), HttpStatusCode.PreconditionRequired);
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "ticket 4", "\"AAAAAAAAAAE=\""), HttpStatusCode.PreconditionFailed);
        var noReason = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "  ", etag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(noReason.GetProperty("errors").TryGetProperty("reason", out _), noReason.GetRawText());
        var tooLong = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, new string('r', 501), etag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(tooLong.GetProperty("errors").TryGetProperty("reason", out _), tooLong.GetRawText());

        // Cleared: the store follows the group value again, with no row of its own; the other store keeps its value.
        var cleared = await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "Store uses the group name", etag);
        await ExpectAsync(cleared, HttpStatusCode.NoContent);
        Assert.Null(cleared.Headers.ETag);
        var sender = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.SmsSenderName);
        Assert.Equal(("Group Motors", "tenant"), (sender.GetProperty("value").GetString(), sender.GetProperty("source").GetString()));
        Assert.Equal(JsonValueKind.Null, sender.GetProperty("rowVersion").ValueKind);
        var other = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={b}")), SettingKeys.SmsSenderName);
        Assert.Equal(("Store B Motors", "rooftop"), (other.GetProperty("value").GetString(), other.GetProperty("source").GetString()));
        var group = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings")), SettingKeys.SmsSenderName);
        Assert.Equal("Group Motors", group.GetProperty("value").GetString());

        // Nothing left to clear: 404.
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "again", etag), HttpStatusCode.NotFound, NotFound);

        // A store-only setting falls back to its default.
        var rate = $"/ops/tenants/{tenantId}/settings/{SettingKeys.SmsCampaignRatePerMinute}";
        var rateSet = await PutAsync(op.Client, rate, new { rooftopId = a, value = "60", reason = "ticket 5" });
        await ExpectAsync(rateSet, HttpStatusCode.NoContent);
        await ExpectAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsCampaignRatePerMinute, a, "back to the brand rate", rateSet.Headers.ETag!.Tag),
            HttpStatusCode.NoContent);
        var rateRow = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.SmsCampaignRatePerMinute);
        Assert.Equal((JsonValueKind.Null, "default"), (rateRow.GetProperty("value").ValueKind, rateRow.GetProperty("source").GetString()));

        // Audited: the entity row is a Delete carrying the old value, with tier and reason; the Ops: row names the operator.
        var delete = (await AuditAsync(tenantId, nameof(TenantSetting))).First(r => r.Action == "Delete");
        Assert.Equal(("Operator", "Store uses the group name"), (delete.ActorTier, delete.Reason));
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var deleted = await Db.QueryAsync(admin,
            "SELECT TOP 1 BeforeJson FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantSetting' AND Action = N'Delete' ORDER BY At, Id", ("@t", tenantId));
        Assert.Contains("Store A Motors", (string)deleted.Single()[0]!, StringComparison.Ordinal);
        var opsRows = await Db.QueryAsync(admin,
            "SELECT ActorTier, Reason, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:ClearSetting' ORDER BY At, Id", ("@t", tenantId));
        Assert.Equal(2, opsRows.Count);
        Assert.Equal(("Operator", "Store uses the group name"), ((string?)opsRows[0][0], (string?)opsRows[0][1]));
        Assert.Contains(op.AccountId.ToString(), (string)opsRows[0][2]!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(a.ToString(), (string)opsRows[0][2]!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Clear_is_for_a_store_value_only()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();
        var set = await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "Store A", reason = "ticket" });
        await ExpectAsync(set, HttpStatusCode.NoContent);
        var etag = set.Headers.ETag!.Tag;

        // No rooftopId: the group value is not cleared by this operation (400 errors.rooftopId).
        var group = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, null, "ticket", etag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(group.GetProperty("errors").TryGetProperty("rooftopId", out _), group.GetRawText());
        // A group-only setting cannot be set per store, so there is nothing to clear (400 errors.rooftopId).
        var scope = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.CampaignAudienceScope, a, "ticket", etag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(scope.GetProperty("errors").TryGetProperty("rooftopId", out _), scope.GetRawText());
        await ProblemAsync(await ClearAsync(op.Client, tenantId, "NoSuchKey", a, "ticket", etag), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, Guid.NewGuid(), "ticket", etag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await ClearAsync(op.Client, Guid.NewGuid(), SettingKeys.SmsSenderName, a, "ticket", etag), HttpStatusCode.NotFound, NotFound);

        // The impersonation header is refused, and a dealer cannot reach the operation.
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "ticket", etag, impersonate: tenantId), HttpStatusCode.Forbidden, Forbidden);
        var dealer = await DealerAsync(tenantId, a);
        var refused = await ClearAsync(dealer.Client, tenantId, SettingKeys.SmsSenderName, a, "ticket", etag);
        Assert.True(refused.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"got {(int)refused.StatusCode}");

        // The value is still there.
        var row = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.SmsSenderName);
        Assert.Equal(("Store A", "rooftop"), (row.GetProperty("value").GetString(), row.GetProperty("source").GetString()));
        Assert.DoesNotContain(await AuditAsync(tenantId, nameof(TenantSetting)), r => r.Action == "Delete");
    }

    [Fact]
    public async Task Clear_checks_the_quiet_hours_window_the_store_falls_back_to()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();
        async Task<string> SetAsync(string key, Guid? rooftopId, string value)
        {
            var response = await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{key}", new { rooftopId, value, reason = "ticket" });
            await ExpectAsync(response, HttpStatusCode.NoContent);
            return response.Headers.ETag!.Tag;
        }

        // The store's window is 08:00-09:00; the group's start is 10:00 (the store overrides both keys, so the group write is allowed).
        var storeStart = await SetAsync(SettingKeys.QuietHoursStart, a, "08:00");
        var storeEnd = await SetAsync(SettingKeys.QuietHoursEnd, a, "09:00");
        await SetAsync(SettingKeys.QuietHoursStart, null, "10:00");

        // Clearing the store's start would leave it 10:00-09:00: refused, and the row stays.
        var refused = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.QuietHoursStart, a, "ticket", storeStart), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(refused.GetProperty("errors").TryGetProperty("value", out _), refused.GetRawText());
        var start = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.QuietHoursStart);
        Assert.Equal(("08:00", "rooftop"), (start.GetProperty("value").GetString(), start.GetProperty("source").GetString()));

        // Clearing the store's end leaves 08:00-21:00 (the default end): allowed.
        await ExpectAsync(await ClearAsync(op.Client, tenantId, SettingKeys.QuietHoursEnd, a, "ticket", storeEnd), HttpStatusCode.NoContent);
        var end = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.QuietHoursEnd);
        Assert.Equal(("21:00", "default"), (end.GetProperty("value").GetString(), end.GetProperty("source").GetString()));
    }

    [Fact]
    public async Task Clear_refuses_a_malformed_version_and_another_tenants_store()
    {
        var (tenantId, a, _) = await TenantAsync();
        var (_, otherStore, _) = await TenantAsync();
        var op = await OperatorAsync();
        var set = await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "Store A", reason = "ticket" });
        await ExpectAsync(set, HttpStatusCode.NoContent);

        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, a, "ticket", "not-a-version"), HttpStatusCode.PreconditionFailed);
        // A real store, but another dealer's: not found here (RLS hides it).
        await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.SmsSenderName, otherStore, "ticket", set.Headers.ETag!.Tag), HttpStatusCode.NotFound, NotFound);
        var row = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.SmsSenderName);
        Assert.Equal("rooftop", row.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Clear_loses_to_a_change_made_between_its_read_and_its_delete()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();
        await ExpectAsync(await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.SmsSenderName}", new { rooftopId = a, value = "Store A", reason = "ticket" }),
            HttpStatusCode.NoContent);
        byte[] version;
        await using (var read = TenantScope.Create(Sql, tenantId))
            version = (await read.Set<TenantSetting>().SingleAsync(s => s.RooftopId == a && s.Key == SettingKeys.SmsSenderName)).RowVersion;

        // Someone else changes the row after the service has read and checked it, just before its delete is saved.
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.PlatformConnectionString)
            .AddInterceptors(new ChangeBeforeSave(Sql, tenantId, a)).Options;
        await using (var db = new PlatformDbContext(options, new PinnedTenant(tenantId)))
        {
            var result = await _api.Services.GetRequiredService<SettingsService>()
                .ClearAsync(db, tenantId, a, SettingKeys.SmsSenderName, EditableBy.Operator, "ticket", new SettingPrecondition(version), CancellationToken.None);
            Assert.IsType<SettingWriteResult.PreconditionFailed>(result);
        }

        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal("Changed meanwhile", (await check.Set<TenantSetting>().SingleAsync(s => s.RooftopId == a && s.Key == SettingKeys.SmsSenderName)).Value);
    }

    [Fact]
    public async Task Clear_of_a_setting_without_a_validator_falls_back_to_the_group_value()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();
        var path = $"/ops/tenants/{tenantId}/settings/{SettingKeys.PostalAddress}";
        await ExpectAsync(await PutAsync(op.Client, path, new { value = "1 Group Street\nSpringfield", reason = "ticket" }), HttpStatusCode.NoContent);
        var set = await PutAsync(op.Client, path, new { rooftopId = a, value = "2 Store Road", reason = "ticket" });
        await ExpectAsync(set, HttpStatusCode.NoContent);

        await ExpectAsync(await ClearAsync(op.Client, tenantId, SettingKeys.PostalAddress, a, "Use the group address", set.Headers.ETag!.Tag), HttpStatusCode.NoContent);
        var row = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.PostalAddress);
        Assert.Equal(("1 Group Street\nSpringfield", "tenant"), (row.GetProperty("value").GetString(), row.GetProperty("source").GetString()));
    }

    [Fact]
    public async Task Clear_refuses_when_the_group_value_it_would_follow_is_not_valid()
    {
        var (tenantId, a, _) = await TenantAsync();
        var op = await OperatorAsync();
        var set = await PutAsync(op.Client, $"/ops/tenants/{tenantId}/settings/{SettingKeys.PostalAddress}", new { rooftopId = a, value = "1 Example Street", reason = "ticket" });
        await ExpectAsync(set, HttpStatusCode.NoContent);
        // A group value written outside the settings service (PostalAddress has no validator, only the type check).
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = SettingKeys.PostalAddress, Value = "Bad\tvalue" });
            await db.SaveChangesAsync();
        }

        var refused = await ProblemAsync(await ClearAsync(op.Client, tenantId, SettingKeys.PostalAddress, a, "ticket", set.Headers.ETag!.Tag), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(refused.GetProperty("errors").TryGetProperty("value", out _), refused.GetRawText());
        var row = Item(await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{tenantId}/settings?rooftopId={a}")), SettingKeys.PostalAddress);
        Assert.Equal("rooftop", row.GetProperty("source").GetString());
    }

    // ---------------------------------------------------------------- Plan 7 Task 1: a dealer clears a store's own value

    private static Task<HttpResponseMessage> DealerClearAsync(HttpClient client, string key, Guid? rooftopId, string? ifMatch,
        Guid? impersonate = null, string? session = null, string route = "/api/settings")
    {
        var path = $"{route}/{key}" + (rooftopId is { } r ? $"?rooftopId={r}" : "");
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        if (session is not null)
            request.Headers.TryAddWithoutValidation("X-Impersonation-Session", session);
        return client.SendAsync(request);
    }

    /// <summary>The dealer writes <paramref name="value"/> for <paramref name="key"/> (at <paramref name="rooftopId"/>, or the group) and gets the ETag.</summary>
    private static async Task<string> DealerPutAsync(HttpClient client, string key, Guid? rooftopId, string value, string? ifMatch = null)
    {
        var response = await PutAsync(client, $"/api/settings/{key}", new { rooftopId, value }, ifMatch);
        await ExpectAsync(response, HttpStatusCode.NoContent);
        return response.Headers.ETag!.Tag;
    }

    private async Task<(string Value, byte[] Version)?> StoreRowAsync(Guid tenantId, Guid rooftopId, string key)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var row = await db.Set<TenantSetting>().AsNoTracking().SingleOrDefaultAsync(s => s.RooftopId == rooftopId && s.Key == key);
        return row is null ? null : (row.Value, row.RowVersion);
    }

    [Fact]
    public async Task Dealer_clears_a_store_value_back_to_the_group_value()
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);
        await DealerPutAsync(dealer.Client, SettingKeys.SmsSenderName, null, "Group Motors");
        var etag = await DealerPutAsync(dealer.Client, SettingKeys.SmsSenderName, a, "Store A Motors");
        await DealerPutAsync(dealer.Client, SettingKeys.SmsSenderName, b, "Store B Motors");

        var cleared = await DealerClearAsync(dealer.Client, SettingKeys.SmsSenderName, a, etag);
        await ExpectAsync(cleared, HttpStatusCode.NoContent);
        Assert.Null(cleared.Headers.ETag);

        // Store A follows the group value again, with no row of its own; store B keeps its value; the group value is untouched.
        var sender = Item(await JsonAsync(await dealer.Client.GetAsync($"/api/settings?rooftopId={a}")), SettingKeys.SmsSenderName);
        Assert.Equal(("Group Motors", "tenant"), (sender.GetProperty("value").GetString(), sender.GetProperty("source").GetString()));
        Assert.Equal(JsonValueKind.Null, sender.GetProperty("rowVersion").ValueKind);
        Assert.Null(await StoreRowAsync(tenantId, a, SettingKeys.SmsSenderName));
        Assert.Equal("Store B Motors", (await StoreRowAsync(tenantId, b, SettingKeys.SmsSenderName))!.Value.Value);
        var group = Item(await JsonAsync(await dealer.Client.GetAsync("/api/settings")), SettingKeys.SmsSenderName);
        Assert.Equal("Group Motors", group.GetProperty("value").GetString());

        // A second clear finds nothing of the store's own: 404.
        await ProblemAsync(await DealerClearAsync(dealer.Client, SettingKeys.SmsSenderName, a, etag), HttpStatusCode.NotFound, NotFound);

        // Audited once, as the dealer: a Delete of the row with tier Dealer, the user, no reason, and no Ops: row.
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT Action, ActorTier, UserId, Reason, OperatorSubject FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'TenantSetting' AND (Action = N'Delete' OR Action LIKE N'Ops:%')",
            ("@t", tenantId));
        var delete = Assert.Single(rows);
        Assert.Equal(("Delete", "Dealer", (Guid?)dealer.UserId, (string?)null, (string?)null),
            ((string)delete[0]!, (string?)delete[1], (Guid?)delete[2], (string?)delete[3], (string?)delete[4]));
    }

    public static TheoryData<string> ClearRefusalKinds =>
        ["no-if-match", "stale", "no-store-value", "missing-rooftop", "operator-tier-key", "outside-stores", "another-dealers-store", "quiet-hours-pair", "unknown-key"];

    [Theory]
    [MemberData(nameof(ClearRefusalKinds))]
    public async Task Clear_refusals(string kind)
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);
        var etag = await DealerPutAsync(dealer.Client, SettingKeys.SmsSenderName, a, "Store A Motors");
        var key = SettingKeys.SmsSenderName;
        var watched = a;
        HttpResponseMessage response;
        switch (kind)
        {
            case "no-if-match":
                response = await DealerClearAsync(dealer.Client, key, a, null);
                await ProblemAsync(response, HttpStatusCode.PreconditionRequired);
                break;
            case "stale":
                await DealerPutAsync(dealer.Client, key, a, "Store A Motors Two", etag);
                await ProblemAsync(await DealerClearAsync(dealer.Client, key, a, etag), HttpStatusCode.PreconditionFailed);
                break;
            case "no-store-value":
                await ProblemAsync(await DealerClearAsync(dealer.Client, key, b, etag), HttpStatusCode.NotFound, NotFound);
                break;
            case "missing-rooftop":
                await DealerPutAsync(dealer.Client, key, null, "Group Motors");
                var group = await ProblemAsync(await DealerClearAsync(dealer.Client, key, null, etag), HttpStatusCode.BadRequest, ValidationFailed);
                Assert.True(group.GetProperty("errors").TryGetProperty("rooftopId", out _), group.GetRawText());
                Assert.Equal("Group Motors", Item(await JsonAsync(await dealer.Client.GetAsync("/api/settings")), key).GetProperty("value").GetString());
                break;
            case "operator-tier-key":
                // TimeZone is a staff setting (tier Operator): the service refuses it before anything is read or deleted.
                await using (var db = TenantScope.Create(Sql, tenantId))
                {
                    db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = SettingKeys.TimeZone, Value = "Central Standard Time" });
                    await db.SaveChangesAsync();
                }
                key = SettingKeys.TimeZone;
                var zone = await StoreRowAsync(tenantId, a, key);
                await ProblemAsync(await DealerClearAsync(dealer.Client, key, a, "\"" + Convert.ToBase64String(zone!.Value.Version) + "\""),
                    HttpStatusCode.Forbidden, Forbidden);
                break;
            case "outside-stores":
                // A user configuring only store A cannot clear store B's value: B is not one of their stores (404, as for the PUT).
                var bEtag = await DealerPutAsync(dealer.Client, key, b, "Store B Motors");
                var onlyA = await DealerAsync(tenantId, a);
                await ProblemAsync(await DealerClearAsync(onlyA.Client, key, b, bEtag), HttpStatusCode.NotFound, NotFound);
                watched = b;
                break;
            case "another-dealers-store":
                // A real store id of another dealer, with a value of its own: not found here, and that dealer's row is untouched.
                var (otherTenant, otherA, _) = await TenantAsync();
                var otherDealer = await DealerAsync(otherTenant, otherA);
                var otherEtag = await DealerPutAsync(otherDealer.Client, key, otherA, "Other Dealer Motors");
                await ProblemAsync(await DealerClearAsync(dealer.Client, key, otherA, otherEtag), HttpStatusCode.NotFound, NotFound);
                Assert.Equal("Other Dealer Motors", (await StoreRowAsync(otherTenant, otherA, key))!.Value.Value);
                break;
            case "quiet-hours-pair":
                // The store's window is 08:00-09:00 and the group starts at 10:00: clearing the store's start would leave 10:00-09:00.
                var start = await DealerPutAsync(dealer.Client, SettingKeys.QuietHoursStart, a, "08:00");
                await DealerPutAsync(dealer.Client, SettingKeys.QuietHoursEnd, a, "09:00");
                await DealerPutAsync(dealer.Client, SettingKeys.QuietHoursStart, null, "10:00");
                key = SettingKeys.QuietHoursStart;
                var refused = await ProblemAsync(await DealerClearAsync(dealer.Client, key, a, start), HttpStatusCode.BadRequest, ValidationFailed);
                Assert.True(refused.GetProperty("errors").TryGetProperty("value", out _), refused.GetRawText());
                break;
            case "unknown-key":
                var unknown = await ProblemAsync(await DealerClearAsync(dealer.Client, "NoSuchKey", a, etag), HttpStatusCode.BadRequest, ValidationFailed);
                Assert.True(unknown.GetProperty("errors").TryGetProperty("key", out _), unknown.GetRawText());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        // Whatever the refusal, the watched store still has its own value, and nothing was deleted.
        Assert.NotNull(await StoreRowAsync(tenantId, watched, key));
        Assert.DoesNotContain(await AuditAsync(tenantId, nameof(TenantSetting)), r => r.Action == "Delete");
    }

    [Fact]
    public async Task Clear_is_refused_under_an_impersonation_session()
    {
        var (tenantId, a, b) = await TenantAsync();
        var dealer = await DealerAsync(tenantId, a, b);
        var etag = await DealerPutAsync(dealer.Client, SettingKeys.SmsSenderName, a, "Store A Motors");
        var before = (await StoreRowAsync(tenantId, a, SettingKeys.SmsSenderName))!.Value.Version;
        var op = await OperatorAsync();
        var session = (await ImpersonationTestSessions.StartSessionAsync(op, tenantId)).SessionId.ToString("D");

        // The endpoint is not on the impersonation write list: the middleware refuses it, with or without a session.
        var refused = await ProblemAsync(await DealerClearAsync(op.Client, SettingKeys.SmsSenderName, a, etag, tenantId, session), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal("Impersonation is read-only.", refused.GetProperty("title").GetString());
        await ProblemAsync(await DealerClearAsync(op.Client, SettingKeys.SmsSenderName, a, etag, tenantId), HttpStatusCode.Forbidden, Forbidden);

        // Belt and braces: were the handler ever marked by mistake, it still refuses while impersonating. A test-only route maps the same
        // handler WITH the marker, so the middleware and the write guard let the session through and only the handler's own check remains.
        await using var marked = _api.WithWebHostBuilder(h => h.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, MarkedClearProbe>()));
        var markedOp = await OperatorSignIn.CreateAsync(marked.Services, () => marked.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        var markedSession = (await ImpersonationTestSessions.StartSessionAsync(markedOp, tenantId)).SessionId.ToString("D");
        var probe = await ProblemAsync(await DealerClearAsync(markedOp.Client, SettingKeys.SmsSenderName, a, etag, tenantId, markedSession, MarkedClearProbe.Route),
            HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal("Staff cannot clear a store's value while viewing as the dealer.", probe.GetProperty("title").GetString());

        // Nothing deleted, the row version unchanged, no Delete audited.
        var after = await StoreRowAsync(tenantId, a, SettingKeys.SmsSenderName);
        Assert.Equal(("Store A Motors", Convert.ToBase64String(before)), (after!.Value.Value, Convert.ToBase64String(after.Value.Version)));
        Assert.DoesNotContain(await AuditAsync(tenantId, nameof(TenantSetting)), r => r.Action == "Delete");
        // The dealer can still clear it with the same version.
        await ExpectAsync(await DealerClearAsync(dealer.Client, SettingKeys.SmsSenderName, a, etag), HttpStatusCode.NoContent);
    }

    /// <summary>Test-only: the dealer clear handler mapped WITH <c>AllowImpersonatedWrite</c> under <see cref="Route"/>, to prove the handler's own refusal.</summary>
    private sealed class MarkedClearProbe : IStartupFilter
    {
        public const string Route = "/test/marked-settings-clear";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            var endpoints = app.Properties["__EndpointRouteBuilder"] as IEndpointRouteBuilder
                ?? throw new InvalidOperationException("The host has no global endpoint route builder.");
            endpoints.MapDelete(Route + "/{key}", SettingsEndpoints.ClearAsync).RequirePermission("crm.configure").AllowImpersonatedWrite();
        };
    }

    [Fact]
    public async Task Service_refuses_an_operator_tier_key_before_any_delete()
    {
        // Plan 7 Task 1: the app login may now delete settings rows (its own tenant's); the service still refuses a staff (Operator-tier)
        // key for a dealer before it reads or deletes anything, so the new grant widens nothing a dealer can clear.
        var (tenantId, a, _) = await TenantAsync();
        byte[] version;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var row = new TenantSetting { TenantId = tenantId, RooftopId = a, Key = SettingKeys.TimeZone, Value = "Central Standard Time" };
            db.Add(row);
            await db.SaveChangesAsync();
            version = row.RowVersion;
        }

        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).AddInterceptors(new NoSave()).Options;
        await using (var app = new PlatformDbContext(options, new PinnedTenant(tenantId)))
        {
            var result = await _api.Services.GetRequiredService<SettingsService>()
                .ClearAsync(app, tenantId, a, SettingKeys.TimeZone, EditableBy.Dealer, null, new SettingPrecondition(version), CancellationToken.None);
            Assert.IsType<SettingWriteResult.NotEditable>(result);
        }
        Assert.Equal("Central Standard Time", (await StoreRowAsync(tenantId, a, SettingKeys.TimeZone))!.Value.Value);
    }

    /// <summary>Fails the test if the context tries to save anything.</summary>
    private sealed class NoSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The service saved for a key the caller may not change.");
    }

    private sealed record PinnedTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }

    /// <summary>Before the first save, updates the rooftop's sender name on its own connection (a new row version).</summary>
    private sealed class ChangeBeforeSave(SqlServerFixture sql, Guid tenantId, Guid rooftopId) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await using var admin = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
                await Db.ScalarAsync(admin, "UPDATE platform.TenantSetting SET Value = N'Changed meanwhile' WHERE RooftopId = @r AND [Key] = @k",
                    ("@r", rooftopId), ("@k", SettingKeys.SmsSenderName));
            }
            return result;
        }
    }
}
