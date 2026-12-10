using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// Plan 5 Task 10: the dealer administration API (<c>/api/admin</c>). Every endpoint needs <c>tenant.admin</c> at every rooftop of the tenant
/// (GroupAdmin; never GeneralManager); staff reach the GETs only with an impersonation session; the one write (the dealer's own provider keys)
/// is refused under impersonation, takes only dealer-owned connections of the caller's tenant (else 404) and never returns, logs or audits the
/// keys. Responses never carry another tenant's rows, a staff member's identity, a session reason, Before/After JSON or provider text. Every
/// key and token here is obviously fake (the repo is public).
/// </summary>
[Collection("platform")]
public sealed class AdminEndpointTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string ImpersonateHeader = "X-Impersonate-Tenant";
    private const string SessionHeader = "X-Impersonation-Session";
    private const string SessionReason = "Ticket 9921: dealer asked support to review their messaging setup";
    private const string Staff = "DealerDynamo staff";

    // Distinctive fake secrets, searched for in responses, logs and the audit trail.
    private const string SendGridKeyA = "fake-admin-sendgrid-key-aaaa-6161";
    private const string SendGridKeyA2 = "fake-admin-sendgrid-key-aaa2-6262";
    private const string PlatformToken = "fake-admin-platform-twilio-token-7373";
    private const string PlatformSubaccountSid = "ACfakeadmin0000000000000000000099";
    private const string PlatformServiceSid = "MGfakeadmin0000000000000000000098";

    private static readonly string[] Gets = ["/api/admin/overview", "/api/admin/onboarding", "/api/admin/entitlements", "/api/admin/usage",
        "/api/admin/lead-sources", "/api/admin/connections", "/api/admin/history"];

    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];
    private readonly List<string> _seen = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        await _api.DisposeAsync();
    }

    private sealed record Host(WebApplicationFactory<ApiEntryPoint> App, FakeSendGridProvisioning SendGridState, Operator Op)
    {
        public IServiceProvider Services => App.Services;

        public HttpClient NewClient() => App.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        });
    }

    private async Task<Host> HostAsync()
    {
        var twilio = new FakeTwilio { Provisioning = new FakeTwilioProvisioning() };
        var sendGridState = new FakeSendGridProvisioning();
        var sendGrid = new FakeSendGrid { Provisioning = sendGridState };
        var app = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.UseFakeProviders(twilio, sendGrid)));
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        return new Host(app, sendGridState, op);
    }

    private static string[] Template(string code) => ReferenceData.RoleTemplates.Single(t => t.Code == code).Permissions;

    /// <summary>A signed-in tenant user holding the role template <paramref name="template"/> at each of <paramref name="rooftops"/>.</summary>
    private async Task<SignedInUser> UserAsync(Host h, Guid tenantId, string template, string displayName, params Guid[] rooftops)
    {
        var user = await TestSignIn.CreateAsync(Sql, h.NewClient, tenantId, _api.Time, displayName: displayName);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Template(template), rooftops);
        return user;
    }

    private async Task GrantAsync(Guid tenantId, string key, string value = "true")
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT-ADMIN", "test grant reason", default));
    }

    private async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> SendAsync(
        HttpClient client, HttpMethod method, string path, object? body = null, string? ifMatch = null, Guid? impersonate = null, string? session = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        if (session is not null)
            request.Headers.TryAddWithoutValidation(SessionHeader, session);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {response.Content.Headers} {text}");
        return (response.StatusCode, text, response);
    }

    private async Task<JsonElement> ExpectAsync(
        HttpClient client, HttpMethod method, string path, HttpStatusCode expected, object? body = null, string? ifMatch = null, Guid? impersonate = null,
        string? session = null, string? problemType = null)
    {
        var (status, text, _) = await SendAsync(client, method, path, body, ifMatch, impersonate, session);
        Assert.True(expected == status, $"{method} {path}: expected {(int)expected}, got {(int)status}: {text}"
            + (status == HttpStatusCode.InternalServerError
                ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)]))
                : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return json;
    }

    private Task<JsonElement> GetAsync(HttpClient client, string path, HttpStatusCode expected = HttpStatusCode.OK, Guid? impersonate = null, string? session = null) =>
        ExpectAsync(client, HttpMethod.Get, path, expected, impersonate: impersonate, session: session);

    private static async Task<Guid> StartSessionAsync(Operator op, Guid tenantId)
    {
        var response = await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/impersonation", new { reason = SessionReason });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("sessionId").GetGuid();
    }

    private async Task<(Guid Id, string ETag)> CreateConnectionAsync(Host h, Guid tenantId, string provider, string ownership, object? config)
    {
        var (status, text, response) = await SendAsync(h.Op.Client, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections",
            new { provider, channel = provider == "Twilio" ? "Sms" : "Email", ownership, config });
        Assert.True(status == HttpStatusCode.Created, text);
        return (JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid(), response.Headers.ETag!.Tag);
    }

    private async Task<string> OpsPutSecretAsync(Host h, Guid tenantId, Guid connectionId, object credentials, string etag)
    {
        var (status, text, response) = await SendAsync(h.Op.Client, HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{connectionId}/secret",
            new { credentials }, etag);
        Assert.True(status == HttpStatusCode.NoContent, text);
        return response.Headers.ETag!.Tag;
    }

    /// <summary>A dealer-owned SendGrid connection (email.dealerOwnedAccount) whose first key staff set, and a managed Twilio connection with a secret.</summary>
    private async Task<(Guid Dealer, Guid Managed)> ConnectionsAsync(Host h, Guid tenantId)
    {
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        h.SendGridState.AddDealerAccount(SendGridKeyA, 8101);
        h.SendGridState.AddDealerAccount(SendGridKeyA2, 8101);
        var (dealer, dealerETag) = await CreateConnectionAsync(h, tenantId, "SendGrid", "Dealer", null);
        await OpsPutSecretAsync(h, tenantId, dealer, new { sendGridApiKey = SendGridKeyA }, dealerETag);
        var (managed, managedETag) = await CreateConnectionAsync(h, tenantId, "Twilio", "Platform",
            new { subaccountSid = PlatformSubaccountSid, messagingServiceSid = PlatformServiceSid });
        await OpsPutSecretAsync(h, tenantId, managed, new { twilioAuthToken = PlatformToken }, managedETag);
        return (dealer, managed);
    }

    private async Task<ProviderConnection> ConnectionRowAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == connectionId);
    }

    private async Task<string> AuditTrailAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N''), ISNULL(Reason, N'') FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        return string.Join("\n", rows.Select(r => string.Join(" | ", r)));
    }

    private string LogText => string.Join("\n", _api.Logs.Entries.Select(e => e.AllText));

    private static void AssertAbsent(string text, params string[] values)
    {
        foreach (var value in values)
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] Names(JsonElement element) => element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    // ---------------------------------------------------------------- who may enter

    [Fact]
    public async Task General_manager_is_refused_group_admin_is_allowed()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var manager = await UserAsync(h, tenantId, "GeneralManager", "Gina Manager", a, b);
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Gary Admin", a, b);

        foreach (var path in Gets)
            await GetAsync(manager.Client, path, HttpStatusCode.Forbidden);
        var overview = await GetAsync(admin.Client, "/api/admin/overview");
        Assert.Equal(["channels", "status", "trialEndsAt"], Names(overview));
        Assert.Equal("Active", overview.GetProperty("status").GetString());
        var channels = overview.GetProperty("channels").EnumerateArray().ToList();
        Assert.Equal(["Sms", "Email"], channels.Select(c => c.GetProperty("channel").GetString()!).ToArray());
        Assert.All(channels, c =>
        {
            Assert.Equal(["accountMode", "channel", "live"], Names(c));
            Assert.Equal("Managed", c.GetProperty("accountMode").GetString());
            Assert.False(c.GetProperty("live").GetBoolean());
        });
        foreach (var path in Gets)
            await GetAsync(admin.Client, path);
    }

    [Fact]
    public async Task Admin_at_only_some_rooftops_is_refused()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var (dealer, _) = await ConnectionsAsync(h, tenantId);
        // GroupAdmin at one rooftop and General Manager at the other: tenant.admin at only some rooftops.
        var partial = await UserAsync(h, tenantId, "GroupAdmin", "Pat Partial", a);
        await CrmTestData.GrantAsync(Sql, tenantId, partial.UserId, Template("GeneralManager"), b);

        foreach (var path in Gets)
            await GetAsync(partial.Client, path, HttpStatusCode.Forbidden);
        var row = await ConnectionRowAsync(tenantId, dealer);
        await ExpectAsync(partial.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", HttpStatusCode.Forbidden,
            new { credentials = new { sendGridApiKey = SendGridKeyA2 } }, IfMatch.ETag(row.RowVersion), problemType: Forbidden);
        Assert.Equal(1, (await ConnectionRowAsync(tenantId, dealer)).SecretVersion);
    }

    [Fact]
    public async Task Me_reports_is_tenant_admin()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Ada Admin", a, b);
        var manager = await UserAsync(h, tenantId, "GeneralManager", "Max Manager", a, b);
        var partial = await UserAsync(h, tenantId, "GroupAdmin", "Pia Partial", a);

        Assert.True((await GetAsync(admin.Client, "/api/me")).GetProperty("isTenantAdmin").GetBoolean());
        Assert.False((await GetAsync(manager.Client, "/api/me")).GetProperty("isTenantAdmin").GetBoolean());
        Assert.False((await GetAsync(partial.Client, "/api/me")).GetProperty("isTenantAdmin").GetBoolean());
    }

    // ---------------------------------------------------------------- staff

    [Fact]
    public async Task Staff_with_session_can_read_admin_area()
    {
        var h = await HostAsync();
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Admin");
        await ConnectionsAsync(h, tenantId);
        var session = (await StartSessionAsync(h.Op, tenantId)).ToString("D");

        foreach (var path in Gets.Append($"/api/admin/usage?rooftopId={a}"))
            await GetAsync(h.Op.Client, path, impersonate: tenantId, session: session);
        var connections = await GetAsync(h.Op.Client, "/api/admin/connections", impersonate: tenantId, session: session);
        Assert.Equal(2, connections.GetArrayLength());
        Assert.All(_seen, s => AssertAbsent(s, SendGridKeyA, PlatformToken));
    }

    [Fact]
    public async Task Staff_without_session_cannot()
    {
        var h = await HostAsync();
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Admin");
        await StartSessionAsync(h.Op, tenantId); // a live session that the request does not name changes nothing

        foreach (var path in Gets)
            await ExpectAsync(h.Op.Client, HttpMethod.Get, path, HttpStatusCode.Forbidden, impersonate: tenantId, problemType: Forbidden);
        // Without the impersonation header at all an operator gets no tenant data.
        foreach (var path in Gets)
            await GetAsync(h.Op.Client, path, HttpStatusCode.Forbidden);
    }

    // ---------------------------------------------------------------- connections and keys

    [Fact]
    public async Task Connections_never_return_a_secret()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var (dealer, managed) = await ConnectionsAsync(h, tenantId);
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Cora Admin", a, b);

        var list = await GetAsync(admin.Client, "/api/admin/connections");
        var text = list.GetRawText();
        AssertAbsent(text, SendGridKeyA, PlatformToken, PlatformSubaccountSid, PlatformServiceSid, "verifiedAccountRef", h.Op.AccountId.ToString(), "config", "ciphertext",
            "encryptionKeyId", "secretVersion");

        var mine = list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == dealer);
        // Plan 6 Task 2: providerHandlesStopReply joins the allow-list (a Twilio connection's STOP-reply setting; null for SendGrid).
        Assert.Equal(["channel", "id", "lastErrorCode", "lastVerifiedAt", "ownership", "provider", "providerHandlesStopReply", "rooftopId", "rowVersion",
            "secretHint", "secretSetAt", "secretSetBy", "status"], Names(mine));
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("providerHandlesStopReply").ValueKind);
        Assert.Equal(("Email", "SendGrid", "Dealer", "6161"), (mine.GetProperty("channel").GetString(), mine.GetProperty("provider").GetString(),
            mine.GetProperty("ownership").GetString(), mine.GetProperty("secretHint").GetString()));
        Assert.Equal(Staff, mine.GetProperty("secretSetBy").GetString());
        Assert.Equal(JsonValueKind.String, mine.GetProperty("secretSetAt").ValueKind);

        // A managed connection: that it exists, its channel and status, that it is managed; nothing about its secret.
        var theirs = list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == managed);
        Assert.Equal(("Sms", "Managed"), (theirs.GetProperty("channel").GetString(), theirs.GetProperty("ownership").GetString()));
        Assert.Equal(Names(mine), Names(theirs));
        Assert.False(theirs.GetProperty("providerHandlesStopReply").GetBoolean()); // a setting, not a secret: shown for a managed connection too
        foreach (var field in new[] { "secretHint", "secretSetAt", "secretSetBy", "lastVerifiedAt", "lastErrorCode", "rowVersion" })
            Assert.Equal(JsonValueKind.Null, theirs.GetProperty(field).ValueKind);
    }

    [Fact]
    public async Task Dealer_can_put_keys_only_on_dealer_owned_connection()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var (dealer, managed) = await ConnectionsAsync(h, tenantId);
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Dana Admin", a, b);
        var body = new { credentials = new { sendGridApiKey = SendGridKeyA2 } };

        // A managed (platform-owned) connection: 404, as for one that does not exist.
        var managedRow = await ConnectionRowAsync(tenantId, managed);
        await ExpectAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{managed}/secret", HttpStatusCode.NotFound,
            new { credentials = new { twilioAuthToken = "fake-admin-new-token-1111" } }, IfMatch.ETag(managedRow.RowVersion));
        await ExpectAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{Guid.NewGuid()}/secret", HttpStatusCode.NotFound, body, "\"AAAAAAAAAAA=\"");
        Assert.Equal((1, "7373"), ((await ConnectionRowAsync(tenantId, managed)).SecretVersion, (await ConnectionRowAsync(tenantId, managed)).SecretHint));

        // If-Match: required (428), and stale is 412.
        var list = await GetAsync(admin.Client, "/api/admin/connections");
        var etag = "\"" + list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == dealer).GetProperty("rowVersion").GetString() + "\"";
        await ExpectAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", HttpStatusCode.PreconditionRequired, body);
        await ExpectAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", HttpStatusCode.PreconditionFailed, body, "\"AAAAAAAAAAA=\"");
        Assert.Equal(1, (await ConnectionRowAsync(tenantId, dealer)).SecretVersion);

        // The dealer's own connection: verified, stored, 204 with the new ETag; the actor is the user.
        var (status, text, response) = await SendAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", body, etag);
        Assert.True(status == HttpStatusCode.NoContent, text);
        var row = await ConnectionRowAsync(tenantId, dealer);
        Assert.Equal((2, "6262", admin.UserId.ToString("D")), (row.SecretVersion, row.SecretHint, row.SecretSetBy));
        Assert.Equal(IfMatch.ETag(row.RowVersion), response.Headers.ETag!.Tag);

        var mine = (await GetAsync(admin.Client, "/api/admin/connections")).EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == dealer);
        Assert.Equal(("6262", "Dana Admin"), (mine.GetProperty("secretHint").GetString(), mine.GetProperty("secretSetBy").GetString()));

        // A key the provider refuses: 400 with the reason code only, nothing stored, and the row's new ETag for a retry.
        var refused = await SendAsync(admin.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret",
            new { credentials = new { sendGridApiKey = "fake-admin-sendgrid-key-unknown-6363" } }, IfMatch.ETag(row.RowVersion));
        Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Text);
        Assert.Equal("sendgrid-auth-failed", JsonDocument.Parse(refused.Text).RootElement.GetProperty("errors").GetProperty("credentials").GetString());
        var after = await ConnectionRowAsync(tenantId, dealer);
        Assert.Equal((2, "6262"), (after.SecretVersion, after.SecretHint));
        Assert.Equal(IfMatch.ETag(after.RowVersion), refused.Response.Headers.ETag!.Tag);

        Assert.All(_seen, s => AssertAbsent(s, SendGridKeyA, SendGridKeyA2, "fake-admin-sendgrid-key", "fake-admin-new-token"));
        AssertAbsent(LogText, SendGridKeyA, SendGridKeyA2, "fake-admin-sendgrid-key", "fake-admin-new-token");
        AssertAbsent(await AuditTrailAsync(tenantId), SendGridKeyA, SendGridKeyA2, "fake-admin-sendgrid-key", "fake-admin-new-token");
    }

    [Fact]
    public async Task Keys_cannot_be_put_under_impersonation()
    {
        var h = await HostAsync();
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Admin");
        var (dealer, _) = await ConnectionsAsync(h, tenantId);
        var session = (await StartSessionAsync(h.Op, tenantId)).ToString("D");
        var row = await ConnectionRowAsync(tenantId, dealer);
        var body = new { credentials = new { sendGridApiKey = SendGridKeyA2 } };

        await ExpectAsync(h.Op.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", HttpStatusCode.Forbidden, body,
            IfMatch.ETag(row.RowVersion), tenantId, session, Forbidden);
        await ExpectAsync(h.Op.Client, HttpMethod.Put, $"/api/admin/connections/{dealer}/secret", HttpStatusCode.Forbidden, body,
            IfMatch.ETag(row.RowVersion), tenantId, null, Forbidden);
        var after = await ConnectionRowAsync(tenantId, dealer);
        Assert.Equal((1, "6161"), (after.SecretVersion, after.SecretHint));
        Assert.Equal(row.RowVersion, after.RowVersion);
        Assert.All(_seen, s => AssertAbsent(s, SendGridKeyA2));

        // The handler's own check, past the middleware: an impersonating request (with a session) is 403 before anything is read or verified
        // (the context, the service and the logger are never touched: null here).
        var request = new RequestTenantContext();
        request.SetImpersonation(tenantId, h.Op.AccountId.ToString(), Guid.Parse(session), SessionReason);
        var http = new DefaultHttpContext();
        http.Request.Headers.IfMatch = IfMatch.ETag(row.RowVersion);
        var result = await AdminEndpoints.PutSecretAsync(dealer, new AdminEndpoints.PutSecretRequest(new ProviderCredentials(null, null, null, SendGridKeyA2)),
            http, request, null!, null!, null!, default);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(1, (await ConnectionRowAsync(tenantId, dealer)).SecretVersion);
    }

    // ---------------------------------------------------------------- usage, history, onboarding

    [Fact]
    public async Task Usage_shows_no_blocking_for_dealer_owned()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Uma Admin", a, b);
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        await GrantAsync(tenantId, EntitlementKeys.EmailIncluded);
        await GrantAsync(tenantId, EntitlementKeys.EmailMonthlyAllowance, "100");
        await GrantAsync(tenantId, EntitlementKeys.SmsIncluded);
        await GrantAsync(tenantId, EntitlementKeys.SmsMonthlyAllowance, "100");
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var period = await h.Services.GetRequiredService<UsageMeter>().PeriodStartAsync(tenantId, a, now, default);
        var alerted = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = a, Channel = ProviderChannel.Email, PeriodStart = period, Units = 120, Alerted80At = alerted, Alerted100At = alerted });
            db.Add(new MessageUsage { TenantId = tenantId, RooftopId = a, Channel = ProviderChannel.Sms, PeriodStart = period, Units = 85, Alerted80At = alerted });
            await db.SaveChangesAsync();
        }

        var usage = (await GetAsync(admin.Client, $"/api/admin/usage?rooftopId={a}")).EnumerateArray().ToDictionary(u => u.GetProperty("channel").GetString()!);
        Assert.All(usage.Values, u => Assert.Equal(["allowance", "blocksAtAllowance", "channel", "crossed100At", "crossed80At", "periodStart", "units", "unlimited"], Names(u)));
        var email = usage["Email"];
        Assert.Equal((120, 100, false, false), (email.GetProperty("units").GetInt32(), email.GetProperty("allowance").GetInt32(),
            email.GetProperty("unlimited").GetBoolean(), email.GetProperty("blocksAtAllowance").GetBoolean()));
        Assert.Equal(period.ToString("yyyy-MM-dd"), email.GetProperty("periodStart").GetString());
        Assert.Equal(JsonValueKind.String, email.GetProperty("crossed100At").ValueKind);
        var sms = usage["Sms"];
        Assert.Equal((85, 100, false, true), (sms.GetProperty("units").GetInt32(), sms.GetProperty("allowance").GetInt32(),
            sms.GetProperty("unlimited").GetBoolean(), sms.GetProperty("blocksAtAllowance").GetBoolean()));
        Assert.Equal(JsonValueKind.String, sms.GetProperty("crossed80At").ValueKind);
        Assert.Equal(JsonValueKind.Null, sms.GetProperty("crossed100At").ValueKind);

        // Another rooftop's period has no usage yet; an unknown rooftop is 404.
        var other = (await GetAsync(admin.Client, $"/api/admin/usage?rooftopId={b}")).EnumerateArray().ToList();
        Assert.All(other, u => Assert.Equal(0, u.GetProperty("units").GetInt32()));
        await GetAsync(admin.Client, $"/api/admin/usage?rooftopId={Guid.NewGuid()}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task History_names_staff_generically()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Hana Historian", a, b);
        var session = (await StartSessionAsync(h.Op, tenantId)).ToString("D");

        // Staff change a setting under the session; the admin changes one themselves.
        await ExpectAsync(h.Op.Client, HttpMethod.Put, $"/api/settings/{SettingKeys.SmsSenderName}", HttpStatusCode.NoContent,
            new { rooftopId = a, value = "Staff Typed Name" }, impersonate: tenantId, session: session);
        await ExpectAsync(admin.Client, HttpMethod.Put, $"/api/settings/{SettingKeys.SmsSenderName}", HttpStatusCode.NoContent,
            new { rooftopId = b, value = "Admin Typed Name" });

        var history = await GetAsync(admin.Client, "/api/admin/history");
        var rows = history.EnumerateArray().ToList();
        Assert.All(rows, r => Assert.Equal(["action", "actor", "at", "entityType"], Names(r)));
        var settings = rows.Where(r => r.GetProperty("entityType").GetString() == nameof(TenantSetting)).ToList();
        Assert.Equal(2, settings.Count);
        // Newest first: the admin's change, then the staff change.
        Assert.Equal(["Hana Historian", Staff], settings.Select(r => r.GetProperty("actor").GetString()!).ToArray());
        Assert.Contains(rows, r => r.GetProperty("action").GetString() == "Ops:ImpersonationStart" && r.GetProperty("actor").GetString() == Staff);
        // Never the per-request "Impersonate" rows, nor reads.
        Assert.DoesNotContain(rows, r => r.GetProperty("action").GetString() == "Impersonate");

        var text = history.GetRawText();
        AssertAbsent(text, h.Op.AccountId.ToString(), SessionReason, "Ticket 9921", "Staff Typed Name", "Admin Typed Name", session, "before", "after");

        // take: newest first, at most what was asked; out of range is refused.
        var one = await GetAsync(admin.Client, "/api/admin/history?take=1");
        Assert.Equal(rows[0].GetRawText(), Assert.Single(one.EnumerateArray()).GetRawText());
        Assert.Equal(rows.Count, (await GetAsync(admin.Client, "/api/admin/history?take=500")).GetArrayLength());
        await GetAsync(admin.Client, "/api/admin/history?take=0", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Onboarding_shows_reason_codes_not_provider_text()
    {
        var h = await HostAsync();
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Admin");
        var admin = await UserAsync(h, tenantId, "GroupAdmin", "Olga Onboard", a, b);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new MessagingOnboarding { TenantId = tenantId, Track = OnboardingTrack.SmsBrand, Step = "business-profile", Status = OnboardingStepStatus.Done,
                ProviderRef = "BUfakeadmin00000000000000000000077", UpdatedByName = h.Op.AccountId.ToString() });
            db.Add(new MessagingOnboarding { TenantId = tenantId, Track = OnboardingTrack.SmsBrand, Step = "brand", Status = OnboardingStepStatus.Failed,
                ProviderRef = "BNfakeadmin00000000000000000000076", LastError = "Raw provider text for ACfakeparent000000000000000000075 rejected",
                UpdatedByName = "twilio-provisioning" });
            db.Add(new MessagingOnboarding { TenantId = tenantId, Track = OnboardingTrack.SmsRooftop, RooftopId = a, Step = "number",
                Status = OnboardingStepStatus.ActionRequired, LastError = "number-already-assigned", UpdatedByName = "twilio-provisioning" });
            await db.SaveChangesAsync();
        }

        var overview = await GetAsync(admin.Client, "/api/admin/onboarding");
        var text = overview.GetRawText();
        AssertAbsent(text, "BUfakeadmin", "BNfakeadmin", "ACfakeparent", "Raw provider text", h.Op.AccountId.ToString(), "twilio-provisioning", "rowVersion",
            "providerRef", "updatedBy\"");

        var tracks = overview.GetProperty("tracks").EnumerateArray().ToDictionary(t => t.GetProperty("track").GetString()!);
        var brand = tracks["SmsBrand"].GetProperty("units").EnumerateArray().First().GetProperty("steps").EnumerateArray()
            .ToDictionary(s => s.GetProperty("step").GetString()!);
        Assert.Equal(["adopted", "hasProfile", "message", "reasonCode", "status", "step", "updatedAt"], Names(brand["brand"]));
        Assert.Equal(("Failed", "provider-error"), (brand["brand"].GetProperty("status").GetString(), brand["brand"].GetProperty("reasonCode").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(brand["brand"].GetProperty("message").GetString()));
        Assert.True(brand["business-profile"].GetProperty("hasProfile").ValueKind is JsonValueKind.False or JsonValueKind.True);
        var number = tracks["SmsRooftop"].GetProperty("units").EnumerateArray().Single(u => u.GetProperty("rooftopId").GetGuid() == a)
            .GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "number");
        Assert.Equal("number-already-assigned", number.GetProperty("reasonCode").GetString());
    }

    // ---------------------------------------------------------------- tenant isolation

    [Fact]
    public async Task Other_tenant_sees_nothing()
    {
        var h = await HostAsync();
        var (tenantA, a1, a2) = await CrmTestData.TenantAsync(Sql, "AdminA");
        var (tenantB, b1, b2) = await CrmTestData.TenantAsync(Sql, "AdminB");
        var (dealerA, managedA) = await ConnectionsAsync(h, tenantA);
        var adminA = await UserAsync(h, tenantA, "GroupAdmin", "Alpha Admin-Only-A", a1, a2);
        var adminB = await UserAsync(h, tenantB, "GroupAdmin", "Bravo Admin", b1, b2);

        // Tenant A: a lead source on the allowlist, usage, a setting changed by A's admin.
        var source = new LeadSource { TenantId = tenantA, Name = "Source-Only-A " + Guid.NewGuid().ToString("N")[..6], Category = LeadSourceCategory.Internet };
        await using (var db = TenantScope.Create(Sql, tenantA))
        {
            db.Add(source);
            await db.SaveChangesAsync();
        }
        await ExpectAsync(h.Op.Client, HttpMethod.Post, $"/ops/tenants/{tenantA}/third-party-consent-sources", HttpStatusCode.Created,
            new { leadSourceId = source.Id, reason = "Contract A-17 indemnity acknowledged" });
        await using (var db = TenantScope.Create(Sql, tenantA))
        {
            db.Add(new MessageUsage { TenantId = tenantA, RooftopId = null, Channel = ProviderChannel.Email,
                PeriodStart = await h.Services.GetRequiredService<UsageMeter>().PeriodStartAsync(tenantA, null, _api.Time.GetUtcNow().UtcDateTime, default), Units = 4321 });
            await db.SaveChangesAsync();
        }
        await ExpectAsync(adminA.Client, HttpMethod.Put, $"/api/settings/{SettingKeys.SmsSenderName}", HttpStatusCode.NoContent, new { rooftopId = a1, value = "A Motors" });

        // A sees its own rows (so the checks below are not vacuous).
        var leadSourcesA = await GetAsync(adminA.Client, "/api/admin/lead-sources");
        var mine = Assert.Single(leadSourcesA.EnumerateArray());
        Assert.Equal(["approvedAt", "leadSourceId", "leadSourceName"], Names(mine));
        AssertAbsent(leadSourcesA.GetRawText(), "Contract A-17", h.Op.AccountId.ToString());
        Assert.Equal(2, (await GetAsync(adminA.Client, "/api/admin/connections")).GetArrayLength());
        var entitlementsA = await GetAsync(adminA.Client, "/api/admin/entitlements");
        var granted = Assert.Single(entitlementsA.EnumerateArray());
        Assert.Equal(["effectiveFrom", "effectiveTo", "key", "rooftopId", "value"], Names(granted));
        AssertAbsent(entitlementsA.GetRawText(), "TEST-CONTRACT-ADMIN", "test grant reason");
        Assert.Contains((await GetAsync(adminA.Client, "/api/admin/usage")).EnumerateArray(), u => u.GetProperty("units").GetInt32() == 4321);
        Assert.Contains((await GetAsync(adminA.Client, "/api/admin/history")).EnumerateArray(), r => r.GetProperty("actor").GetString() == "Alpha Admin-Only-A");

        // B sees none of it, on every GET.
        var forbiddenValues = new[] { tenantA.ToString(), a1.ToString(), a2.ToString(), dealerA.ToString(), managedA.ToString(), source.Id.ToString(), source.Name,
            "Alpha Admin-Only-A" };
        foreach (var path in Gets)
            AssertAbsent((await GetAsync(adminB.Client, path)).GetRawText(), forbiddenValues);
        Assert.Equal(0, (await GetAsync(adminB.Client, "/api/admin/connections")).GetArrayLength());
        Assert.Equal(0, (await GetAsync(adminB.Client, "/api/admin/lead-sources")).GetArrayLength());
        Assert.Equal(0, (await GetAsync(adminB.Client, "/api/admin/entitlements")).GetArrayLength());
        Assert.All((await GetAsync(adminB.Client, "/api/admin/usage")).EnumerateArray(), u => Assert.Equal(0, u.GetProperty("units").GetInt32()));

        // A's rooftop and A's connection do not exist for B.
        await GetAsync(adminB.Client, $"/api/admin/usage?rooftopId={a1}", HttpStatusCode.NotFound);
        var rowA = await ConnectionRowAsync(tenantA, dealerA);
        await ExpectAsync(adminB.Client, HttpMethod.Put, $"/api/admin/connections/{dealerA}/secret", HttpStatusCode.NotFound,
            new { credentials = new { sendGridApiKey = SendGridKeyA2 } }, IfMatch.ETag(rowA.RowVersion));
        Assert.Equal(1, (await ConnectionRowAsync(tenantA, dealerA)).SecretVersion);
    }
}
