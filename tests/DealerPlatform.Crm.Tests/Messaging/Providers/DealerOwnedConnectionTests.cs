using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Integration;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Providers;

/// <summary>
/// Plan 5 Task 7: dealer-owned provider accounts. A per-channel entitlement (<c>sms.dealerOwnedAccount</c>, <c>email.dealerOwnedAccount</c>,
/// tenant level) decides whether a channel's connections are platform-managed or the dealer's own; a dealer-owned connection's keys are verified
/// with the provider (Twilio account fetch, SendGrid scopes) before they are stored through the encrypted, write-only secret path. A rejected
/// key stores nothing (not even a hint); only a reason code reaches <c>LastError</c> and the response. Against the stateful fakes; every SID,
/// token and key here is obviously fake (the repo is public).
/// </summary>
[Collection("platform")]
public sealed class DealerOwnedConnectionTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Conflict = "https://dealer-platform/errors/conflict";
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string MessagingServiceSid = "MGtest00000000000000000000000077";

    // Distinctive fake keys, searched for in responses, logs and the audit trail.
    private const string WrongToken = "fake-dealer-wrong-token-9191";
    private const string SendGridKeyA = "fake-dealer-sendgrid-key-aaaa-5151";
    private const string SendGridKeyB = "fake-dealer-sendgrid-key-bbbb-5252";
    private const string SendGridKeyNarrow = "fake-dealer-sendgrid-key-narrow-5353";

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

    private sealed record Host(WebApplicationFactory<ApiEntryPoint> App, FakeTwilio Twilio, FakeTwilioProvisioning TwilioState, FakeSendGrid SendGrid,
        FakeSendGridProvisioning SendGridState, Operator Op)
    {
        public IServiceProvider Services => App.Services;
    }

    /// <summary>The API with both providers answered by fresh stateful fakes (through the hosts' own named clients) and the Twilio parent configured.</summary>
    private async Task<Host> HostAsync()
    {
        var twilioState = new FakeTwilioProvisioning();
        var twilio = new FakeTwilio { Provisioning = twilioState };
        var sendGridState = new FakeSendGridProvisioning();
        var sendGrid = new FakeSendGrid { Provisioning = sendGridState };
        var app = _api.WithWebHostBuilder(b =>
        {
            b.UseSetting(MessagingProviders.TwilioParentAccountSidKey, FakeTwilioProvisioning.ParentSid);
            b.UseSetting(MessagingProviders.TwilioParentAuthTokenKey, FakeTwilioProvisioning.ParentToken);
            b.ConfigureTestServices(s => s.UseFakeProviders(twilio, sendGrid));
        });
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        return new Host(app, twilio, twilioState, sendGrid, sendGridState, op);
    }

    private async Task<Guid> TenantAsync()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Down");
        return tenantId;
    }

    private async Task GrantAsync(Guid tenantId, string key, string value = "true")
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", default));
    }

    private async Task<(JsonElement Body, HttpResponseMessage Response)> SendAsync(
        Host h, HttpMethod method, string path, object? body, HttpStatusCode expected, string? problemType = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await h.Op.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {response.Content.Headers} {text}");
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}"
            + (response.StatusCode == HttpStatusCode.InternalServerError
                ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)]))
                : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return (json, response);
    }

    private static string ETag(HttpResponseMessage response) => response.Headers.ETag?.Tag ?? throw new InvalidOperationException("no ETag");

    /// <summary>The 409's reason code (the problem's <c>reasonCode</c> extension).</summary>
    private static string? ReasonCode(JsonElement problem) => problem.TryGetProperty("reasonCode", out var code) ? code.GetString() : null;

    private static string CredentialsError(JsonElement problem) => problem.GetProperty("errors").GetProperty("credentials").GetString()!;

    private Task<(JsonElement Body, HttpResponseMessage Response)> CreateAsync(
        Host h, Guid tenantId, string provider, string? ownership, object? config, HttpStatusCode expected = HttpStatusCode.Created, string? problemType = null) =>
        SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections",
            new { provider, channel = provider == "Twilio" ? "Sms" : "Email", ownership, config }, expected, problemType);

    private Task<(JsonElement Body, HttpResponseMessage Response)> PutSecretAsync(
        Host h, Guid tenantId, Guid connectionId, object credentials, string etag, HttpStatusCode expected = HttpStatusCode.NoContent, string? problemType = null) =>
        SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{connectionId}/secret", new { credentials }, expected, problemType, etag);

    private async Task<JsonElement> ConnectionViewAsync(Host h, Guid tenantId, Guid connectionId)
    {
        var (list, _) = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{tenantId}/connections", null, HttpStatusCode.OK);
        return list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == connectionId);
    }

    private static string IfMatchOf(JsonElement view) => "\"" + view.GetProperty("rowVersion").GetString() + "\"";

    private async Task<ProviderConnection> RowAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == connectionId);
    }

    /// <summary>The tenant's whole audit trail as text.</summary>
    private async Task<string> AuditTrailAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N''), ISNULL(Reason, N'') FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        return string.Join("\n", rows.Select(r => string.Join(" | ", r)));
    }

    private string LogText => string.Join("\n", _api.Logs.Entries.Select(e => e.AllText));

    private static void AssertAbsent(string text, params string[] secrets)
    {
        foreach (var secret in secrets)
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A dealer's own Twilio account at the fake (an account authenticated by its own SID and token), and a Draft dealer-owned connection on it.</summary>
    private async Task<(Guid ConnectionId, string ETag, FakeTwilioProvisioning.Obj Account)> DealerTwilioAsync(Host h, Guid tenantId)
    {
        var account = h.TwilioState.AddAccount("fake-dealer-own-account");
        var (created, response) = await CreateAsync(h, tenantId, "Twilio", "Dealer",
            new { accountSid = account.Sid, messagingServiceSid = MessagingServiceSid, region = "Us1" });
        Assert.Equal("Dealer", created.GetProperty("ownership").GetString());
        return (created.GetProperty("id").GetGuid(), ETag(response), account);
    }

    // ---------------------------------------------------------------- entitlement and mode

    [Fact]
    public async Task Dealer_owned_connection_needs_the_entitlement()
    {
        var h = await HostAsync();
        var (tenantId, rooftop, _) = await CrmTestData.TenantAsync(Sql, "Down");
        var account = h.TwilioState.AddAccount("fake-dealer-own-account");

        // Without the entitlement a dealer-owned connection is refused, for either channel.
        var (refused, _) = await CreateAsync(h, tenantId, "Twilio", "Dealer", new { accountSid = account.Sid }, HttpStatusCode.Conflict, Conflict);
        Assert.Equal("account-mode-mismatch", ReasonCode(refused));
        Assert.Equal("account-mode-mismatch", ReasonCode((await CreateAsync(h, tenantId, "SendGrid", "Dealer", null, HttpStatusCode.Conflict, Conflict)).Body));

        // With it (SMS only): a Twilio connection must name the dealer's account.
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        await CreateAsync(h, tenantId, "Twilio", "Dealer", new { region = "Us1" }, HttpStatusCode.BadRequest, ValidationFailed);
        await CreateAsync(h, tenantId, "Twilio", "Dealer", new { accountSid = "../../x" }, HttpStatusCode.BadRequest, ValidationFailed);
        var (created, _) = await CreateAsync(h, tenantId, "Twilio", "Dealer", new { accountSid = account.Sid });
        Assert.Equal(("Dealer", "Draft", 0), (created.GetProperty("ownership").GetString(), created.GetProperty("status").GetString(),
            created.GetProperty("secretVersion").GetInt32()));
        Assert.Equal(account.Sid, created.GetProperty("config").GetProperty("accountSid").GetString());

        // The email channel is still platform-managed.
        Assert.Equal("account-mode-mismatch", ReasonCode((await CreateAsync(h, tenantId, "SendGrid", "Dealer", null, HttpStatusCode.Conflict, Conflict)).Body));
        Assert.Equal("Platform", (await CreateAsync(h, tenantId, "SendGrid", null, null)).Body.GetProperty("ownership").GetString());

        // A rooftop grant of the key is refused (tenant level only), through the ops endpoint too.
        var (grant, _) = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/entitlements",
            new { key = EntitlementKeys.EmailDealerOwnedAccount, value = "true", rooftopId = rooftop, effectiveFrom = CrmTestData.EntitledSince, contractRef = "C-1", reason = "test" },
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(grant.GetProperty("errors").TryGetProperty("rooftopId", out _));
    }

    [Fact]
    public async Task Platform_connection_refused_when_dealer_owned()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();

        // A platform connection made before the switch.
        var (platformConnection, platformResponse) = await CreateAsync(h, tenantId, "Twilio", null, new { subaccountSid = "fake-subaccount" });
        Assert.Equal("Platform", platformConnection.GetProperty("ownership").GetString());

        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);

        // Now platform connections are refused (the ops endpoint, explicitly or by default, and the internal callers' overload).
        Assert.Equal("account-mode-mismatch", ReasonCode((await CreateAsync(h, tenantId, "Twilio", "Platform", null, HttpStatusCode.Conflict, Conflict)).Body));
        Assert.Equal("account-mode-mismatch", ReasonCode((await CreateAsync(h, tenantId, "Twilio", null, null, HttpStatusCode.Conflict, Conflict)).Body));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var result = await h.Services.GetRequiredService<ProviderConnectionService>()
                .CreateAsync(db, tenantId, null, ProviderKind.Twilio, ProviderChannel.Sms, null, default);
            Assert.Equal("account-mode-mismatch", Assert.IsType<ConnectionWriteResult.Conflict>(result).Message);
        }

        // Switching modes is not supported while the other mode's connection is in use: a dealer-owned one is refused until it is disabled.
        var account = h.TwilioState.AddAccount("fake-dealer-own-account");
        Assert.Equal("account-mode-mismatch",
            ReasonCode((await CreateAsync(h, tenantId, "Twilio", "Dealer", new { accountSid = account.Sid }, HttpStatusCode.Conflict, Conflict)).Body));
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{platformConnection.GetProperty("id").GetGuid()}/status",
            new { status = "Disabled", reason = "Dealer brings its own account" }, HttpStatusCode.NoContent, ifMatch: ETag(platformResponse));
        await CreateAsync(h, tenantId, "Twilio", "Dealer", new { accountSid = account.Sid });

        // Creating connections never calls the provider (only a dealer-owned secret write verifies).
        Assert.Empty(h.Twilio.Requests);
    }

    [Fact]
    public async Task Reactivating_a_disabled_connection_of_the_other_mode_is_refused()
    {
        // Final review B2: switching a Disabled connection back on is checked as creating one is.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        var (platformConnection, created) = await CreateAsync(h, tenantId, "Twilio", null, new { subaccountSid = "fake-subaccount" });
        var platformId = platformConnection.GetProperty("id").GetGuid();
        var (_, put) = await PutSecretAsync(h, tenantId, platformId, new { twilioAuthToken = "fake-platform-token-0000b2" }, ETag(created));
        var (_, active) = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{platformId}/status",
            new { status = "Active", reason = "Managed texting" }, HttpStatusCode.NoContent, ifMatch: ETag(put));
        var (_, disabled) = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{platformId}/status",
            new { status = "Disabled", reason = "Dealer brings its own account" }, HttpStatusCode.NoContent, ifMatch: ETag(active));

        // The channel is now dealer-owned by its entitlement (no other connection): the platform connection may not come back.
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (refused, _) = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{platformId}/status",
            new { status = "Active", reason = "Back to managed" }, HttpStatusCode.Conflict, Conflict, ETag(disabled));
        Assert.Equal("account-mode-mismatch", ReasonCode(refused));

        // A dealer-owned connection now exists: still refused, and the row is unchanged (still Disabled).
        await DealerTwilioAsync(h, tenantId);
        (refused, _) = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{platformId}/status",
            new { status = "Active", reason = "Back to managed" }, HttpStatusCode.Conflict, Conflict, ETag(disabled));
        Assert.Equal("account-mode-mismatch", ReasonCode(refused));
        Assert.Equal(ProviderConnectionStatus.Disabled, (await RowAsync(tenantId, platformId)).Status);
    }

    // ---------------------------------------------------------------- verified keys

    [Fact]
    public async Task Verified_keys_are_stored_with_hint_only()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var (keySid, keySecret) = h.TwilioState.AddApiKey(account.Sid);

        var (_, put) = await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret }, etag);

        // Verified with the provider: the account fetched with the token, then an account-scoped resource read with the API key pair.
        var fetch = Assert.Single(h.Twilio.Requests, r => r.Uri.AbsolutePath == $"/2010-04-01/Accounts/{account.Sid}.json");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Sid + ":" + token)), fetch.Authorization);
        var keyCheck = Assert.Single(h.Twilio.Requests, r => r.Uri.AbsolutePath == $"/2010-04-01/Accounts/{account.Sid}/IncomingPhoneNumbers.json");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(keySid + ":" + keySecret)), keyCheck.Authorization);

        var view = await ConnectionViewAsync(h, tenantId, cid);
        Assert.Equal(IfMatchOf(view), ETag(put));
        Assert.Equal((1, token[^4..]), (view.GetProperty("secretVersion").GetInt32(), view.GetProperty("secretHint").GetString()));
        Assert.Equal(JsonValueKind.String, view.GetProperty("lastVerifiedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("lastError").ValueKind);
        Assert.Equal(account.Sid, view.GetProperty("config").GetProperty("verifiedAccountRef").GetString());

        // The stored secret is what was verified.
        var stored = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, cid, 1, default);
        Assert.Equal((token, keySid, keySecret), (stored.TwilioAuthToken, stored.TwilioApiKeySid, stored.TwilioApiKeySecret));

        // The audit trail: the Ops row carries the operator, version and hint only; nothing carries a secret.
        var trail = await AuditTrailAsync(tenantId);
        AssertAbsent(trail, token, keySecret);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
        {
            var ops = (await Db.QueryAsync(admin, "SELECT AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:PutConnectionSecret'", ("@t", tenantId)))
                .Select(r => JsonDocument.Parse((string)r[0]!).RootElement).ToList();
            var row = Assert.Single(ops);
            Assert.Equal(["Hint", "Operator", "Version"], row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(token[^4..], row.GetProperty("Hint").GetString());
        }

        Assert.All(_seen, s => AssertAbsent(s, token, keySecret));
        AssertAbsent(LogText, token, keySecret);
    }

    [Fact]
    public async Task Rejected_keys_keep_previous_secret()
    {
        // Review Focus 5.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var (_, put1) = await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, etag);
        var before = await RowAsync(tenantId, cid);

        // A token Twilio refuses: 400 with the reason code only; the secret, its version and its hint are untouched.
        var (rejected, _) = await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = WrongToken }, ETag(put1), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("twilio-auth-failed", CredentialsError(rejected));
        var after = await RowAsync(tenantId, cid);
        Assert.Equal((1, before.SecretHint, before.SecretSetAt), (after.SecretVersion, after.SecretHint, after.SecretSetAt));
        Assert.Equal("twilio-auth-failed", after.LastError);

        // A wrong API key secret is refused the same way.
        var (keySid, _) = h.TwilioState.AddApiKey(account.Sid);
        var view = await ConnectionViewAsync(h, tenantId, cid);
        var (keyRejected, _) = await PutSecretAsync(h, tenantId, cid,
            new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = "fake-wrong-key-secret-4848" }, IfMatchOf(view), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("twilio-auth-failed", CredentialsError(keyRejected));
        Assert.Equal(1, (await RowAsync(tenantId, cid)).SecretVersion);

        // A send still uses the first keys.
        var sendFake = new FakeTwilio { Respond = _ => FakeTwilio.Json(HttpStatusCode.Created, FakeTwilio.MessageCreated("SMtest00000000000000000000000071", segments: 1)) };
        var provider = new TwilioSmsProvider(new TwilioClient(sendFake.Factory), h.Services.GetRequiredService<ConnectionSecretReader>(),
            h.Services.GetRequiredService<ProviderWebhookRouteService>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Webhooks:PublicBaseUrl"] = ApiFactory.WebhooksPublicBaseUrl }).Build(),
            NullLogger<TwilioSmsProvider>.Instance);
        var row = await RowAsync(tenantId, cid);
        using var config = JsonDocument.Parse(row.ConfigJson);
        // Final review B7: the dealer shape (accountSid, verifiedAccountRef), read as a dealer-owned connection is.
        await provider.SendAsync(new ProviderConnectionContext(tenantId, cid, ProviderKind.Twilio, row.SecretVersion, config.RootElement.Clone())
            {
                Ownership = ConnectionOwnership.Dealer,
            },
            new OutboundSms(Guid.NewGuid(), "+15550000001", "+15550000002", "On my way", 600), default);
        var sent = Assert.Single(sendFake.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Sid + ":" + token)), sent.Authorization);
        Assert.Equal($"/2010-04-01/Accounts/{account.Sid}/Messages.json", sent.Uri.AbsolutePath);

        // Neither the rejected token nor the accepted one reaches a response, a log or the audit trail.
        var trail = await AuditTrailAsync(tenantId);
        AssertAbsent(trail, token, WrongToken, "fake-wrong-key-secret");
        Assert.Contains("twilio-auth-failed", trail, StringComparison.Ordinal);
        Assert.All(_seen, s => AssertAbsent(s, token, WrongToken, "fake-wrong-key-secret"));
        AssertAbsent(LogText, token, WrongToken, "fake-wrong-key-secret");

        // The dealer rotates the token at Twilio; the connection (meanwhile AuthFailed) takes the new one and is Active again.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.IsType<ConnectionWriteResult.Ok>(await h.Services.GetRequiredService<ProviderConnectionService>()
                .SetStatusAsync(db, cid, ProviderConnectionStatus.Active, null, default));
            Assert.True(await h.Services.GetRequiredService<ProviderConnectionService>().MarkAuthFailedAsync(db, cid, "twilio-auth-failed", default));
        }
        account.Fields["auth_token"] = "fake-dealer-rotated-token-6262";
        view = await ConnectionViewAsync(h, tenantId, cid);
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = "fake-dealer-rotated-token-6262" }, IfMatchOf(view));
        var rotated = await RowAsync(tenantId, cid);
        Assert.Equal((2, "6262", ProviderConnectionStatus.Active, (string?)null), (rotated.SecretVersion, rotated.SecretHint, rotated.Status, rotated.LastError));
    }

    [Fact]
    public async Task Keys_for_another_account_are_refused()
    {
        // Review Focus 5.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        h.SendGridState.AddDealerAccount(SendGridKeyA, 7001);
        h.SendGridState.AddDealerAccount(SendGridKeyB, 7002);
        var (created, response) = await CreateAsync(h, tenantId, "SendGrid", "Dealer", null);
        var cid = created.GetProperty("id").GetGuid();

        var (_, put) = await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = SendGridKeyA }, ETag(response));
        var view = await ConnectionViewAsync(h, tenantId, cid);
        Assert.Equal("7001", view.GetProperty("config").GetProperty("verifiedAccountRef").GetString());

        // A valid key, but for another SendGrid account: 409 account-changed, nothing stored.
        var (refused, _) = await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = SendGridKeyB }, ETag(put), HttpStatusCode.Conflict, Conflict);
        Assert.Equal("account-changed", ReasonCode(refused));
        var row = await RowAsync(tenantId, cid);
        Assert.Equal((1, "5151"), (row.SecretVersion, row.SecretHint));
        Assert.Contains("\"verifiedAccountRef\":\"7001\"", row.ConfigJson, StringComparison.Ordinal);
        Assert.Equal(SendGridKeyA, (await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, cid, 1, default)).SendGridApiKey);

        // Another key of the same account is a rotation: accepted.
        h.SendGridState.AddDealerAccount("fake-dealer-sendgrid-key-aaaa2-5454", 7001);
        view = await ConnectionViewAsync(h, tenantId, cid);
        await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = "fake-dealer-sendgrid-key-aaaa2-5454" }, IfMatchOf(view));
        Assert.Equal(2, (await RowAsync(tenantId, cid)).SecretVersion);

        Assert.All(_seen, s => AssertAbsent(s, SendGridKeyA, SendGridKeyB, "fake-dealer-sendgrid-key"));
        AssertAbsent(LogText, SendGridKeyA, SendGridKeyB, "fake-dealer-sendgrid-key");
        AssertAbsent(await AuditTrailAsync(tenantId), SendGridKeyA, SendGridKeyB, "fake-dealer-sendgrid-key");
    }

    /// <summary>Fix round 1: the eight scopes on SendGrid's published API-key list, exactly.</summary>
    private static readonly string[] DocumentedScopes =
    [
        "mail.send", "user.username.read", "user.webhooks.event.settings.read", "user.webhooks.event.settings.update",
        "whitelabel.read", "whitelabel.create", "whitelabel.update", "suppression.bounces.delete",
    ];

    [Fact]
    public async Task Dealer_key_with_the_documented_scopes_is_accepted()
    {
        Assert.Equal(DocumentedScopes.Order(StringComparer.Ordinal), ProviderKeyVerifier.SendGridRequiredScopes.Order(StringComparer.Ordinal));
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        // The eight and nothing more.
        h.SendGridState.AddDealerAccount("fake-dealer-sendgrid-key-exact-5656", 7201, DocumentedScopes);
        var (created, response) = await CreateAsync(h, tenantId, "SendGrid", "Dealer", null);
        var cid = created.GetProperty("id").GetGuid();
        var (_, put) = await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = "fake-dealer-sendgrid-key-exact-5656" }, ETag(response));
        Assert.Equal((1, "7201"), ((await RowAsync(tenantId, cid)).SecretVersion, ConfigValue(await RowAsync(tenantId, cid), "verifiedAccountRef")));
        Assert.NotNull(put);

        // Any one of the eight missing: sendgrid-scope-missing.
        var n = 0;
        foreach (var missing in DocumentedScopes)
        {
            var key = "fake-dealer-sendgrid-key-less-" + (++n).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            h.SendGridState.AddDealerAccount(key, 7300 + n, DocumentedScopes.Where(x => x != missing));
            var t = await GrantedTenantAsync();
            var (c, r) = await CreateAsync(h, t, "SendGrid", "Dealer", null);
            var (refused, _) = await PutSecretAsync(h, t, c.GetProperty("id").GetGuid(), new { sendGridApiKey = key }, ETag(r),
                HttpStatusCode.BadRequest, ValidationFailed);
            Assert.Equal("sendgrid-scope-missing", CredentialsError(refused));
        }

        async Task<Guid> GrantedTenantAsync()
        {
            var granted = await TenantAsync();
            await GrantAsync(granted, EntitlementKeys.EmailDealerOwnedAccount);
            return granted;
        }
    }

    private static string? ConfigValue(ProviderConnection row, string name)
    {
        using var document = JsonDocument.Parse(row.ConfigJson ?? "{}");
        return document.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    [Fact]
    public async Task Sendgrid_key_missing_scope_is_refused()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        h.SendGridState.AddDealerAccount(SendGridKeyNarrow, 7101, ["mail.send", "user.webhooks.event.settings.update", "user.username.read"]);
        var (created, response) = await CreateAsync(h, tenantId, "SendGrid", "Dealer", null);
        var cid = created.GetProperty("id").GetGuid();

        var (refused, _) = await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = SendGridKeyNarrow }, ETag(response), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("sendgrid-scope-missing", CredentialsError(refused));
        // Nothing about the key is stored, not even a hint.
        var row = await RowAsync(tenantId, cid);
        Assert.Equal((0, (string?)null, (DateTime?)null, "sendgrid-scope-missing"), (row.SecretVersion, row.SecretHint, row.SecretSetAt, row.LastError));

        // A key SendGrid does not know: sendgrid-auth-failed.
        var view = await ConnectionViewAsync(h, tenantId, cid);
        var (unknown, _) = await PutSecretAsync(h, tenantId, cid, new { sendGridApiKey = "fake-dealer-sendgrid-unknown-5555" }, IfMatchOf(view),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("sendgrid-auth-failed", CredentialsError(unknown));
        Assert.Equal(0, (await RowAsync(tenantId, cid)).SecretVersion);

        Assert.All(_seen, s => AssertAbsent(s, SendGridKeyNarrow, "fake-dealer-sendgrid-unknown"));
        AssertAbsent(LogText, SendGridKeyNarrow, "fake-dealer-sendgrid-unknown");
        AssertAbsent(await AuditTrailAsync(tenantId), SendGridKeyNarrow, "fake-dealer-sendgrid-unknown");
    }

    [Fact]
    public async Task Messaging_api_is_checked_with_the_credentials_api_calls_use()
    {
        // Final review B6: a Restricted key that may read numbers but not the Messaging API is refused up front, not at adoption.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var (keySid, keySecret) = h.TwilioState.AddApiKey(account.Sid);
        var pair = new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret };

        foreach (var (status, code) in new[] { (HttpStatusCode.Forbidden, "twilio-key-scope-missing"), (HttpStatusCode.Unauthorized, "twilio-auth-failed"),
                     (HttpStatusCode.NotFound, "twilio-auth-failed"), (HttpStatusCode.TooManyRequests, "provider-unreachable"),
                     (HttpStatusCode.ServiceUnavailable, "provider-unreachable") })
        {
            h.TwilioState.Intercept = seen => seen.Uri.Host == "messaging.twilio.com" ? FakeTwilio.Json(status, FakeTwilio.Error(20000 + (int)status, (int)status)) : null;
            var view = await ConnectionViewAsync(h, tenantId, cid);
            var (refused, _) = await PutSecretAsync(h, tenantId, cid, pair, IfMatchOf(view), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.Equal(code, CredentialsError(refused));
            var row = await RowAsync(tenantId, cid);
            Assert.Equal((0, (string?)null, code), (row.SecretVersion, row.SecretHint, row.LastError));
        }

        // The read was made with the key pair (what API calls use), on the documented path.
        var check = h.Twilio.Requests.Last(r => r.Uri.Host == "messaging.twilio.com");
        Assert.Equal(("/v1/Services", "?PageSize=1"), (check.Uri.AbsolutePath, check.Uri.Query));
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(keySid + ":" + keySecret)), check.Authorization);

        // Without a key pair the token is what API calls use: the read is made with it; the account can read the API, so the keys are stored.
        h.TwilioState.Intercept = null;
        var current = await ConnectionViewAsync(h, tenantId, cid);
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, IfMatchOf(current));
        check = h.Twilio.Requests.Last(r => r.Uri.Host == "messaging.twilio.com");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Sid + ":" + token)), check.Authorization);
        Assert.Equal(1, (await RowAsync(tenantId, cid)).SecretVersion);
        Assert.All(_seen, s => AssertAbsent(s, token, keySecret));
    }

    [Fact]
    public async Task Auth_failure_on_a_draft_connection_keeps_it_draft()
    {
        // Final review B10: a Draft connection that met a 401 is not switched on by the next good key PUT (only an Active one returns to Active).
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, etag);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.True(await h.Services.GetRequiredService<ProviderConnectionService>().MarkAuthFailedAsync(db, cid, "twilio-auth-failed", default));
        var failed = await RowAsync(tenantId, cid);
        Assert.Equal((ProviderConnectionStatus.Draft, "twilio-auth-failed"), (failed.Status, failed.LastError));

        account.Fields["auth_token"] = "fake-dealer-rotated-token-1010";
        var view = await ConnectionViewAsync(h, tenantId, cid);
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = "fake-dealer-rotated-token-1010" }, IfMatchOf(view));
        var after = await RowAsync(tenantId, cid);
        Assert.Equal((ProviderConnectionStatus.Draft, (string?)null, 2), (after.Status, after.LastError, after.SecretVersion));
    }

    [Fact]
    public async Task Provider_unreachable_is_reported_not_stored()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];

        // Twilio answers 503 (to the GET and its one retry): provider-unreachable, nothing stored.
        h.TwilioState.Intercept = _ => FakeTwilio.Json(HttpStatusCode.ServiceUnavailable, FakeTwilio.Error(20500, 503));
        var (unreachable, _) = await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, etag, HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("provider-unreachable", CredentialsError(unreachable));
        var row = await RowAsync(tenantId, cid);
        Assert.Equal((0, (string?)null, "provider-unreachable"), (row.SecretVersion, row.SecretHint, row.LastError));

        // A connection that never answers: the same (a transport failure, not a credential problem).
        h.TwilioState.Intercept = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "fake connection refused");
        var view = await ConnectionViewAsync(h, tenantId, cid);
        Assert.Equal("provider-unreachable",
            CredentialsError((await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, IfMatchOf(view), HttpStatusCode.BadRequest, ValidationFailed)).Body));

        // Another refusal: twilio-http-{status}.
        h.TwilioState.Intercept = _ => FakeTwilio.Json(HttpStatusCode.BadRequest, FakeTwilio.Error(20001, 400));
        view = await ConnectionViewAsync(h, tenantId, cid);
        Assert.Equal("twilio-http-400",
            CredentialsError((await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, IfMatchOf(view), HttpStatusCode.BadRequest, ValidationFailed)).Body));

        // A suspended account is refused.
        h.TwilioState.Intercept = null;
        account.Status = "suspended";
        view = await ConnectionViewAsync(h, tenantId, cid);
        Assert.Equal("twilio-account-not-active",
            CredentialsError((await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, IfMatchOf(view), HttpStatusCode.BadRequest, ValidationFailed)).Body));

        // Staff retry once Twilio is back: stored.
        account.Status = "active";
        view = await ConnectionViewAsync(h, tenantId, cid);
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token }, IfMatchOf(view));
        Assert.Equal((1, (string?)null), ((await RowAsync(tenantId, cid)).SecretVersion, (await RowAsync(tenantId, cid)).LastError));

        // SendGrid 500: provider-unreachable as well.
        h.SendGridState.AddDealerAccount(SendGridKeyA, 7201);
        h.SendGridState.Intercept = _ => FakeSendGridProvisioning.Error(HttpStatusCode.InternalServerError);
        var (sg, sgResponse) = await CreateAsync(h, tenantId, "SendGrid", "Dealer", null);
        Assert.Equal("provider-unreachable",
            CredentialsError((await PutSecretAsync(h, tenantId, sg.GetProperty("id").GetGuid(), new { sendGridApiKey = SendGridKeyA }, ETag(sgResponse),
                HttpStatusCode.BadRequest, ValidationFailed)).Body));
        Assert.Equal(0, (await RowAsync(tenantId, sg.GetProperty("id").GetGuid())).SecretVersion);

        Assert.All(_seen, s => AssertAbsent(s, token, SendGridKeyA, "fake connection refused"));
        AssertAbsent(LogText, token, SendGridKeyA);
    }

    [Fact]
    public async Task Concurrent_puts_do_not_interleave()
    {
        // Fix round 1 (review M3): two PUTs with the same ETag really overlap. The first is held inside its verification (the fake waits) until
        // the second has passed the early If-Match check and its own verification, stored and answered; then the first is released, finds the
        // secret version changed under the lock, and is refused (412). The stored secret is the second request's.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var (keySid, keySecret) = h.TwilioState.AddApiKey(account.Sid);

        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        h.TwilioState.Intercept = seen =>
        {
            if (seen.Uri.AbsolutePath.EndsWith($"/Accounts/{account.Sid}.json", StringComparison.Ordinal) && Interlocked.Increment(ref arrivals) == 1)
            {
                firstArrived.TrySetResult();
                Assert.True(releaseFirst.Task.Wait(TimeSpan.FromSeconds(20)), "the first verification was never released");
            }
            return null;
        };

        Task<HttpResponseMessage> PutAsync(object credentials)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{cid}/secret") { Content = JsonContent.Create(new { credentials }) };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            return h.Op.Client.SendAsync(request);
        }

        var first = PutAsync(new { twilioAuthToken = token });
        await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = await PutAsync(new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret });
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.False(first.IsCompleted);
        releaseFirst.SetResult();
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await first).StatusCode);

        var row = await RowAsync(tenantId, cid);
        Assert.Equal(1, row.SecretVersion);
        var stored = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, cid, 1, default);
        Assert.Equal((keySid, keySecret), (stored.TwilioApiKeySid, stored.TwilioApiKeySecret));
    }

    [Fact]
    public async Task Standard_api_key_pair_is_accepted()
    {
        // Fix round 1 (review I1): a Standard key may not read the Accounts resource (Twilio answers 401, 20003); the pair is checked on the
        // account's own phone numbers instead, and an empty list is success.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var (keySid, keySecret) = h.TwilioState.AddApiKey(account.Sid);

        // The fake behaves like Twilio: the key pair cannot fetch the account.
        var fetched = await h.Services.GetRequiredService<TwilioProvisioningClient>()
            .GetAsync(TwilioApiHost.Api, new TwilioAuth(keySid, keySecret), $"/2010-04-01/Accounts/{account.Sid}.json", default);
        Assert.IsType<TwilioCallResult.AuthFailed>(fetched);
        h.Twilio.Requests.Clear();

        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret }, etag);
        var row = await RowAsync(tenantId, cid);
        Assert.Equal((1, (string?)null), (row.SecretVersion, row.LastError));
        Assert.DoesNotContain(h.Twilio.Requests, r => r.Uri.AbsolutePath == $"/2010-04-01/Accounts/{account.Sid}.json"
            && r.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(keySid + ":" + keySecret)));
        AssertAbsent(LogText, token, keySecret);
    }

    [Fact]
    public async Task Key_pair_from_another_account_is_refused()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, etag, account) = await DealerTwilioAsync(h, tenantId);
        var token = account.Fields["auth_token"];
        var other = h.TwilioState.AddAccount("fake-dealer-other-account");
        var (keySid, keySecret) = h.TwilioState.AddApiKey(other.Sid);

        var (refused, response) = await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret },
            etag, HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal("twilio-auth-failed", CredentialsError(refused));
        var row = await RowAsync(tenantId, cid);
        Assert.Equal((0, (string?)null, "twilio-auth-failed"), (row.SecretVersion, row.SecretHint, row.LastError));

        // Fix round 1 (review M5): the refusal carries the connection's new ETag, so a retry with corrected keys succeeds with it.
        Assert.Equal(IfMatchOf(await ConnectionViewAsync(h, tenantId, cid)), ETag(response));
        var (ownSid, ownSecret) = h.TwilioState.AddApiKey(account.Sid);
        await PutSecretAsync(h, tenantId, cid, new { twilioAuthToken = token, twilioApiKeySid = ownSid, twilioApiKeySecret = ownSecret }, ETag(response));
        Assert.Equal(1, (await RowAsync(tenantId, cid)).SecretVersion);

        Assert.All(_seen, x => AssertAbsent(x, token, keySecret, ownSecret));
        AssertAbsent(LogText, token, keySecret, ownSecret);
        AssertAbsent(await AuditTrailAsync(tenantId), token, keySecret, ownSecret);
    }

    [Fact]
    public async Task Platform_secret_path_refuses_dealer_owned_connection()
    {
        // Fix round 1 (review M2): no internal caller can store unverified keys on a dealer-owned connection.
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var (cid, _, account) = await DealerTwilioAsync(h, tenantId);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var result = await h.Services.GetRequiredService<ProviderConnectionService>()
                .PutSecretAsync(db, tenantId, cid, new ProviderCredentials(account.Fields["auth_token"], null, null, null), "internal-caller", default);
            Assert.Equal(ProviderConnectionService.DealerOwnedNeedsVerification, Assert.IsType<ConnectionWriteResult.Conflict>(result).Message);
        }
        Assert.Equal((0, (string?)null), ((await RowAsync(tenantId, cid)).SecretVersion, (await RowAsync(tenantId, cid)).SecretHint));
        Assert.Empty(h.Twilio.Requests);
    }

    // ---------------------------------------------------------------- provisioning

    [Fact]
    public async Task Subaccount_step_refused_in_dealer_owned_mode()
    {
        var h = await HostAsync();
        var tenantId = await TenantAsync();
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        await GrantAsync(tenantId, EntitlementKeys.EmailDealerOwnedAccount);

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var twilio = await h.Services.GetRequiredService<TwilioProvisioning>().SubaccountAsync(db, tenantId, null, "test-operator", default);
            Assert.Equal((ProvisioningProblemKind.Conflict, "account-mode-dealer-owned"),
                (Assert.IsType<ProvisioningResult.Problem>(twilio).Kind, ((ProvisioningResult.Problem)twilio).ReasonCode));
            var sendGrid = await h.Services.GetRequiredService<SendGridProvisioning>().SubuserAsync(db, tenantId, "test-operator", default);
            Assert.Equal((ProvisioningProblemKind.Conflict, "account-mode-dealer-owned"),
                (Assert.IsType<ProvisioningResult.Problem>(sendGrid).Kind, ((ProvisioningResult.Problem)sendGrid).ReasonCode));
        }

        // Nothing was created at either provider, and no connection exists.
        Assert.Empty(h.Twilio.Requests);
        Assert.Empty(h.SendGrid.Requests);
        Assert.Empty(h.TwilioState.Accounts);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Empty(await db.Set<ProviderConnection>().AsNoTracking().ToListAsync());
    }
}
