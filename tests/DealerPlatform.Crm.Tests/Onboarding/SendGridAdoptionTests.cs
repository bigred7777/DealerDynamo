using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Tests.Onboarding;

/// <summary>
/// Plan 5 Task 9: bring-your-own SendGrid. A dealer-owned email channel works inside the dealer's own SendGrid account with the dealer's own key:
/// no subuser, no API key, never the platform's parent key and never an <c>on-behalf-of</c> header. The only changes made in the dealer's
/// account are the signed event webhook (added beside the dealer's own when the plan allows several, else replacing the single one only when the
/// operator says so) and the domain authentication of the dealer's own domain. Email sends only from the dealer's own domain. Against the
/// stateful <see cref="FakeSendGridProvisioning"/>; every key, host and address here is obviously fake.
/// </summary>
[Collection("platform")]
public sealed class SendGridAdoptionTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ProvisioningFailed = "https://dealer-platform/errors/provisioning-failed";
    private const string Parent = FakeDnsZone.DefaultZone;

    // Another system's event webhook URL (with its token: searched for in problem bodies and logs).
    private const string ForeignHook = "https://crm.other-vendor.example/sendgrid/events?token=fake-hook-token-9191";

    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];
    private readonly List<string> _seen = [];
    private int _keys;

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync()
    {
        var now = _api.Time.GetUtcNow().UtcDateTime;
        _api.Time.Advance(now.Date.AddDays(1).AddHours(17) - now);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        await _api.DisposeAsync();
    }

    private sealed record Host(
        WebApplicationFactory<ApiEntryPoint> App, FakeSendGrid Fake, FakeSendGridProvisioning SendGrid, FakeDmarcChecker Dmarc, Operator Op)
    {
        public IServiceProvider Services => App.Services;
    }

    /// <summary>A dealer-owned tenant: its account at the fake (reached with <see cref="Key"/>), its verified, Active connection, its rooftops.</summary>
    private sealed record Dealer(Guid TenantId, Guid RooftopA, Guid RooftopB, Guid ConnectionId, FakeSendGridProvisioning.DealerAccount Account, string Key);

    /// <summary>The API with SendGrid answered by a fresh fake. The platform's parent key is configured unless <paramref name="parentKey"/> is false.</summary>
    private async Task<Host> HostAsync(bool parentKey = true, bool sharedParentDomain = true)
    {
        var sendGrid = new FakeSendGridProvisioning { Zone = new FakeDnsZone() };
        var fake = new FakeSendGrid { Provisioning = sendGrid };
        var dmarc = new FakeDmarcChecker();
        var app = _api.WithWebHostBuilder(b =>
        {
            b.UseSetting(MessagingProviders.SendGridIpsKey + ":0", "192.0.2.10");
            b.UseSetting(MessagingProviders.EmailSharedParentDomainKey, sharedParentDomain ? Parent : "");
            if (!parentKey)
                b.UseSetting(MessagingProviders.SendGridParentApiKeyKey, "");
            b.UseSetting(MessagingProviderOptions.ForceLoggingKey, "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IHttpClientFactory>(fake.Factory);
                s.AddSingleton<IDmarcChecker>(dmarc);
                s.AddSingleton<IDnsZoneClient>(sendGrid.Zone!);
            });
        });
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        return new Host(app, fake, sendGrid, dmarc, op);
    }

    private async Task<(JsonElement Body, HttpResponseMessage Response)> RawAsync(
        Host h, HttpMethod method, string path, object? body, HttpStatusCode expected, string? problemType = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await h.Op.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {text}");
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}"
            + (response.StatusCode == HttpStatusCode.InternalServerError && expected != HttpStatusCode.InternalServerError
                ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)]))
                : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return (json, response);
    }

    private async Task<JsonElement> SendAsync(Host h, HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK,
        string? problemType = null) => (await RawAsync(h, method, path, body, expected, problemType)).Body;

    private Task<JsonElement> ActAsync(Host h, Guid tenantId, string action, object body, HttpStatusCode expected = HttpStatusCode.OK, string? problemType = null) =>
        SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/{action}", body, expected, problemType);

    private Task<JsonElement> ConnectAsync(Host h, Dealer d, bool replaceWebhook = false, HttpStatusCode expected = HttpStatusCode.OK, string? problemType = null) =>
        ActAsync(h, d.TenantId, "adopt", new { replaceWebhook }, expected, problemType ?? (expected == HttpStatusCode.OK ? null : ProvisioningFailed));

    private static string ReasonCode(JsonElement problem) => problem.GetProperty("reasonCode").GetString()!;

    private static string ETag(HttpResponseMessage response) => response.Headers.ETag?.Tag ?? throw new InvalidOperationException("no ETag");

    /// <summary>
    /// A tenant whose email account is its own: <c>email.included</c> and <c>email.dealerOwnedAccount</c>, no onboarding rows, the dealer's account
    /// at the fake, and a dealer-owned SendGrid connection created, verified and activated through the ops endpoints.
    /// </summary>
    private async Task<Dealer> DealerAsync(Host h, long userId = 8101, string? region = null, bool keepOnboarding = false)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Sga");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            if (!keepOnboarding)
                db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new TenantSetting { TenantId = tenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = "America/New_York" });
            await db.SaveChangesAsync();
        }
        await GrantDealerOwnedAsync(tenantId);

        var key = "fake-dealer-sendgrid-adopt-key-" + Interlocked.Increment(ref _keys).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        var account = h.SendGrid.AddDealerAccount(key, userId);
        object body = region is null
            ? new { provider = "SendGrid", channel = "Email", ownership = "Dealer" }
            : new { provider = "SendGrid", channel = "Email", ownership = "Dealer", config = new { region } };
        var (created, createdResponse) = await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections", body, HttpStatusCode.Created);
        var connectionId = created.GetProperty("id").GetGuid();
        var (_, put) = await RawAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{connectionId}/secret",
            new { credentials = new { sendGridApiKey = key } }, HttpStatusCode.NoContent, ifMatch: ETag(createdResponse));
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{connectionId}/status", new { status = "Active", reason = "Dealer key verified" },
            HttpStatusCode.NoContent, ifMatch: ETag(put));
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        return new Dealer(tenantId, a, b, connectionId, account, key);
    }

    private async Task<Guid> GrantDealerOwnedAsync(Guid tenantId)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        var granted = Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.GrantAsync(ops, tenantId, null, EntitlementKeys.EmailDealerOwnedAccount, "true",
            CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", default));
        return granted.EntitlementId;
    }

    private async Task<MessagingOnboarding?> StepAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
    }

    private async Task<ProviderConnection> ConnectionAsync(Dealer d)
    {
        await using var db = TenantScope.Create(Sql, d.TenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == d.ConnectionId);
    }

    private static string? ConfigValue(ProviderConnection connection, string name)
    {
        using var document = JsonDocument.Parse(connection.ConfigJson ?? "{}");
        return document.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private async Task<string?> ActiveKeyAsync(Host h, Dealer d) =>
        await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(d.TenantId, d.ConnectionId, default);

    private static List<FakeSendGridProvisioning.DealerWebhook> Hooks(Dealer d)
    {
        lock (d.Account)
            return d.Account.EventWebhooks.ToList();
    }

    private static FakeSendGridProvisioning.DealerWebhook Ours(Dealer d) =>
        Assert.Single(Hooks(d), w => w.Url?.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/sendgrid/", StringComparison.Ordinal) == true);

    private List<FakeSendGrid.Seen> Writes(Host h) => h.Fake.Requests.Where(r => r.Method != HttpMethod.Get).ToList();

    /// <summary>
    /// The dealer's key on every request, never an <c>on-behalf-of</c> header or the parent key, and nothing created that the brief does not name:
    /// no subuser, no API key (asked or held at the fake).
    /// </summary>
    private static void AssertDealerAccountOnly(Host h, Dealer d)
    {
        Assert.NotEmpty(h.Fake.Requests);
        Assert.All(h.Fake.Requests, r => Assert.Equal("Bearer " + d.Key, r.Authorization));
        Assert.All(h.Fake.Requests, r => Assert.Null(r.OnBehalfOf));
        Assert.DoesNotContain(h.Fake.Requests, r => r.Uri.AbsolutePath.StartsWith("/v3/subusers", StringComparison.Ordinal)
                                                    || r.Uri.AbsolutePath.StartsWith("/v3/api_keys", StringComparison.Ordinal));
        Assert.Empty(h.SendGrid.Subusers);
        Assert.Empty(h.SendGrid.ApiKeys);
    }

    private async Task ReconcileAsync(Host h, Guid tenantId)
    {
        var sp = h.Services;
        var handler = new OnboardingReconcilerJobHandler(sp.GetRequiredService<TwilioProvisioningClient>(), sp.GetRequiredService<ConnectionSecretReader>(),
            sp.GetRequiredService<OnboardingService>(), sp.GetRequiredService<ProviderConnectionService>(), _api.Time,
            sp.GetRequiredService<ILogger<OnboardingReconcilerJobHandler>>(), OnboardingReconcilerJobHandler.DefaultBatchSize,
            sp.GetRequiredService<SendGridProvisioningClient>(), ApiFactory.SendGridParentApiKey, sp.GetRequiredService<ProviderWebhookRouteService>(),
            ApiFactory.WebhooksPublicBaseUrl);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.OnboardingReconcileJob, tenantId, 1, Guid.NewGuid()), db, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>The email live check, cross-checked against the batch answer over every rooftop of the tenant (Plan 5 Task 11).</summary>
    private async Task<bool> LiveAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var status = new ChannelLiveStatus();
        var live = await status.IsLiveAsync(db, tenantId, rooftopId, ContactChannel.Email, default);
        var batch = await status.LiveRooftopsAsync(db, tenantId, await db.Set<Rooftop>().Select(r => r.Id).ToListAsync(), default);
        Assert.Equal(live, batch.Email.Contains(rooftopId));
        return live;
    }

    private async Task<HttpStatusCode> PostEventsAsync(Host h, string routeKey, ECDsa key)
    {
        var body = Encoding.UTF8.GetBytes("""[{"event":"processed","email":"nobody@example.com","timestamp":1700000000}]""");
        var timestamp = FakeSendGrid.Timestamp(_api.Time.GetUtcNow());
        var request = new HttpRequestMessage(HttpMethod.Post, SendGridEmailProvider.EventsPath(routeKey)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation(SendGridSignature.SignatureHeader, FakeSendGrid.Sign(key, timestamp, body));
        request.Headers.TryAddWithoutValidation(SendGridSignature.TimestampHeader, timestamp);
        var client = h.App.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        return (await client.SendAsync(request)).StatusCode;
    }

    /// <summary>The rooftop's own domain, requested, its CNAMEs and DMARC published, and verified: the rooftop's From address moves to it.</summary>
    private async Task<string> OwnDomainLiveAsync(Host h, Dealer d, Guid? rooftopId, string domain)
    {
        var requested = await ActAsync(h, d.TenantId, "own-domain", new { rooftopId, domain });
        foreach (var r in requested.GetProperty("dnsRecords").EnumerateArray())
            h.SendGrid.ExternalDns[r.GetProperty("host").GetString()!] = r.GetProperty("data").GetString()!;
        h.Dmarc.Publish(domain);
        var verified = await ActAsync(h, d.TenantId, "own-domain/verify", new { rooftopId });
        Assert.Equal("Done", verified.GetProperty("status").GetString());
        return domain;
    }

    /// <summary>The group's test email marked delivered (as the reconciler records it) and the operator's <c>EmailGroup/live</c> sign-off.</summary>
    private async Task SignOffAsync(Host h, Dealer d)
    {
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await new OnboardingService(h.Services.GetRequiredService<IFieldEncryptor>()).SetAsync(db, d.TenantId,
                OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend, OnboardingStepStatus.Done, null, null, "test", default));
        await SetLiveAsync(h, d, "Done");
    }

    private async Task SetLiveAsync(Host h, Dealer d, string status, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var live = await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Live);
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/email-group/live", new { status, reason = "Operator sign-off" }, expected,
            expected == HttpStatusCode.OK ? null : ProvisioningFailed, live is null ? null : "\"" + Convert.ToBase64String(live.RowVersion) + "\"");
    }

    private async Task<string?> SenderAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderSender>().AsNoTracking()
            .Where(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Email && s.Status == ProviderSenderStatus.Active)
            .OrderByDescending(s => s.IsDefault).Select(s => s.Address).FirstOrDefaultAsync();
    }

    private async Task<string> EverythingAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var audit = await Db.QueryAsync(admin, "SELECT Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N'') FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        return string.Join("\n", _seen) + string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)) + string.Join("\n", audit.Select(r => string.Join("|", r)));
    }

    // ---- the brief's tests -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Connect_enables_signed_webhook_and_creates_no_subuser()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        // The dealer already has an event webhook of its own; its plan allows several, so ours is added beside it.
        var theirs = h.SendGrid.AddDealerWebhook(d.Account, ForeignHook, signed: true);
        var theirKey = theirs.PublicKey;

        var connected = await ConnectAsync(h, d);
        Assert.Equal(("Done", OnboardingSteps.Subdomain), (connected.GetProperty("status").GetString(), connected.GetProperty("step").GetString()));
        Assert.Equal(d.ConnectionId, connected.GetProperty("connectionId").GetGuid());

        // Ours: enabled, signed, on the active route key's URL, with the events the CRM maps.
        var ours = Ours(d);
        var activeKey = await ActiveKeyAsync(h, d);
        Assert.NotNull(activeKey);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(activeKey!), ours.Url);
        Assert.True(ours.Enabled && ours.Signed);
        foreach (var (name, on) in SendGridProvisioning.WebhookEvents)
            Assert.Equal(on, ours.Events[name]);
        // The dealer's own webhook is untouched.
        Assert.Equal(2, Hooks(d).Count);
        Assert.Equal((ForeignHook, true, true, theirKey), (theirs.Url, theirs.Enabled, theirs.Signed, theirs.PublicKey));

        // The verification key and the webhook id are stored; the connection keeps no subuser.
        var connection = await ConnectionAsync(d);
        Assert.Equal(ours.PublicKey, ConfigValue(connection, "eventWebhookPublicKey"));
        Assert.Equal(ours.Id, ConfigValue(connection, "eventWebhookId"));
        Assert.Null(ConfigValue(connection, "subuser"));
        Assert.Equal(ProviderConnectionStatus.Active, connection.Status);

        // The group's subuser and subdomain are Done, marked adopted.
        var subuser = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))!;
        var subdomain = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, "8101", (string?)null), (subuser.Status, subuser.ProviderRef, subuser.LastError));
        Assert.Equal((OnboardingStepStatus.Done, ours.Id, (string?)null), (subdomain.Status, subdomain.ProviderRef, subdomain.LastError));
        Assert.True(OnboardingService.IsAdopted(subuser.ConfigJson) && OnboardingService.IsAdopted(subdomain.ConfigJson));

        // Only the dealer's key, no on-behalf-of, no subuser or API key; the only writes are our webhook's create, signing and settings.
        AssertDealerAccountOnly(h, d);
        Assert.All(Writes(h), r => Assert.StartsWith("/v3/user/webhooks/event/settings", r.Uri.AbsolutePath, StringComparison.Ordinal));
        Assert.Equal(["POST /v3/user/webhooks/event/settings", $"PATCH /v3/user/webhooks/event/settings/signed/{ours.Id}", $"PATCH /v3/user/webhooks/event/settings/{ours.Id}"],
            Writes(h).Select(r => r.Method.Method + " " + r.Uri.AbsolutePath).ToList());

        // Again: nothing to do, nothing written anywhere.
        var writes = Writes(h).Count;
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(writes, Writes(h).Count);
        Assert.Equal(activeKey, await ActiveKeyAsync(h, d));

        // No key, token or address anywhere we write; the Ops row names the operator.
        var everything = await EverythingAsync(d.TenantId);
        foreach (var secret in new[] { d.Key, "fake-hook-token", ApiFactory.SendGridParentApiKey, "(fake error text)" })
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        Assert.Contains("Ops:ProvisionEmail", everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_warns_before_replacing_foreign_webhook()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        // A plan with a single event webhook, already sending to another system.
        d.Account.MaxWebhooks = 1;
        var theirs = h.SendGrid.AddDealerWebhook(d.Account, ForeignHook);

        var refused = await ConnectAsync(h, d, expected: HttpStatusCode.Conflict);
        Assert.Equal("webhooks-would-be-replaced", ReasonCode(refused));
        // Staff console Task 15: the hosts as data, host names only.
        var named = Assert.Single(refused.GetProperty("webhookHosts").EnumerateArray());
        Assert.Equal(("crm.other-vendor.example", false), (named.GetProperty("host").GetString(), named.GetProperty("ours").GetBoolean()));
        var detail = refused.GetProperty("detail").GetString()!;
        Assert.Contains("crm.other-vendor.example", detail, StringComparison.Ordinal);
        foreach (var fragment in new[] { "fake-hook-token", "token=", "/sendgrid/events", "crm.other-vendor.example/" })
            Assert.DoesNotContain(fragment, _seen.Last(), StringComparison.Ordinal);
        Assert.Empty(Writes(h));
        Assert.Equal(ForeignHook, theirs.Url);
        Assert.Null(await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain));

        // With replaceWebhook the single webhook becomes ours (the same webhook, updated: nothing created).
        var replaced = await ConnectAsync(h, d, replaceWebhook: true);
        Assert.Equal("Done", replaced.GetProperty("status").GetString());
        var hook = Assert.Single(Hooks(d));
        Assert.Equal(theirs.Id, hook.Id);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath((await ActiveKeyAsync(h, d))!), hook.Url);
        Assert.True(hook.Signed && hook.Enabled);
        Assert.DoesNotContain(Writes(h), r => r.Method == HttpMethod.Post);
        AssertDealerAccountOnly(h, d);

        // A plan full of several webhooks is never guessed at: the dealer removes one first (named by host only).
        var full = await DealerAsync(h, userId: 8102);
        full.Account.MaxWebhooks = 2;
        h.SendGrid.AddDealerWebhook(full.Account, ForeignHook);
        h.SendGrid.AddDealerWebhook(full.Account, "https://analytics.third-party.example/in?key=fake-hook-token-9292");
        var limit = await ConnectAsync(h, full, replaceWebhook: true, expected: HttpStatusCode.Conflict);
        Assert.Equal("webhook-limit-reached", ReasonCode(limit));
        Assert.Contains("analytics.third-party.example", limit.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        Assert.Equal(["crm.other-vendor.example", "analytics.third-party.example"],
            limit.GetProperty("webhookHosts").EnumerateArray().Select(w => w.GetProperty("host").GetString()!).Order(StringComparer.Ordinal).Reverse().ToArray());
        Assert.All(limit.GetProperty("webhookHosts").EnumerateArray(), w => Assert.False(w.GetProperty("ours").GetBoolean()));
        Assert.DoesNotContain("fake-hook-token", _seen.Last(), StringComparison.Ordinal);
        Assert.Empty(Writes(h));
    }

    [Fact]
    public async Task Shared_domain_step_refused_in_dealer_owned_mode()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        foreach (var action in new[] { "subuser", "subdomain" })
            Assert.Equal(TwilioProvisioning.AccountModeDealerOwned, ReasonCode(await ActAsync(h, d.TenantId, action, new { }, HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Empty(h.Fake.Requests);
        Assert.Empty(h.SendGrid.Subusers);
        Assert.Null(await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain));

        // The connection's ownership refuses too, even with the entitlement ended (both are checked).
        await using (var ops = TenantScope.Create(Sql, d.TenantId, connectionString: Sql.PlatformConnectionString))
        {
            var grant = await ops.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Key == EntitlementKeys.EmailDealerOwnedAccount);
            var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, grant.Id, DateTime.UtcNow.AddMinutes(-1), "test", default));
        }
        foreach (var action in new[] { "subuser", "subdomain" })
            Assert.Equal(TwilioProvisioning.AccountModeDealerOwned, ReasonCode(await ActAsync(h, d.TenantId, action, new { }, HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Empty(h.Fake.Requests);
    }

    [Fact]
    public async Task Group_cannot_go_live_without_own_domain()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);

        // No shared-domain sender in this mode: the test email needs the rooftop's own domain first.
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        await CrmTestData.CustomerAsync(Sql, d.TenantId, "Test", "Recipient", emails: [to]);
        await Routing.AssignInboundAddressAsync(Sql, d.TenantId, d.RooftopA, "Email", $"crm-{Guid.NewGuid():N}@inbound.dealer.example", "crm");
        var noDomain = await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("own-domain-required", ReasonCode(noDomain));
        Assert.Null(await SenderAsync(d.TenantId, d.RooftopA));

        // The test email was delivered (as the reconciler records it); live still waits for an own domain.
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await new OnboardingService(h.Services.GetRequiredService<IFieldEncryptor>()).SetAsync(db, d.TenantId,
                OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend, OnboardingStepStatus.Done, null, null, "test", default));
        var refused = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/email-group/live",
            new { status = "Done", reason = "Test email delivered" }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("own-domain-required", ReasonCode(refused));
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Live))?.Status);
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));

        // A correction (not Done) is still allowed.
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/email-group/live", new { status = "InProgress", reason = "Waiting for the domain" });

        await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-sga.example");
        var live = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Live))!;
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/email-group/live", new { status = "Done", reason = "Own domain live" },
            HttpStatusCode.OK, ifMatch: "\"" + Convert.ToBase64String(live.RowVersion) + "\"");
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        // Never a sender on the platform's shared domain, for any rooftop.
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.DoesNotContain(await db.Set<ProviderSender>().AsNoTracking().Where(s => s.Channel == ProviderChannel.Email).Select(s => s.Address).ToListAsync(),
                a => a.EndsWith("." + Parent, StringComparison.Ordinal) || a.EndsWith("@" + Parent, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Own_domain_flow_runs_in_dealer_account()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);

        var domain = await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-own.example");
        // The domain authentication lives in the dealer's account, made with the dealer's key.
        var authenticated = Assert.Single(h.SendGrid.Domains.Values);
        Assert.Equal((domain, d.Account.DomainScope), (authenticated.Name, authenticated.Subuser));
        Assert.Contains(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/whitelabel/domains");
        Assert.Contains(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal));
        AssertDealerAccountOnly(h, d);
        var sender = await SenderAsync(d.TenantId, d.RooftopA);
        Assert.EndsWith("@" + domain, sender, StringComparison.Ordinal);
        // Review fix round 1: a verified domain alone does not make the rooftop live: the test email and the operator's sign-off come first.
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        await SignOffAsync(h, d);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopB));

        // A staff email goes out through the normal path with the dealer's key, From the dealer's own domain.
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        var customerId = await CrmTestData.CustomerAsync(Sql, d.TenantId, "Staff", "Recipient", emails: [to]);
        await Routing.AssignInboundAddressAsync(Sql, d.TenantId, d.RooftopA, "Email", $"crm-{Guid.NewGuid():N}@inbound.dealer.example", "crm");
        Guid messageId;
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            messageId = (await h.Services.GetRequiredService<MessageService>().QueueAsync(db,
                new SendMessageInput(customerId, d.RooftopA, ContactChannel.Email, to, null, "<p>Your car is ready.</p>", "Service update"),
                MessagePurpose.Transactional, new HashSet<Guid> { d.RooftopA }, default)).MessageId!.Value;
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        var send = Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath);
        Assert.Equal(("Bearer " + d.Key, (string?)null), (send.Authorization, send.OnBehalfOf));
        Assert.Equal(sender, JsonDocument.Parse(send.Body).RootElement.GetProperty("from").GetProperty("email").GetString());
        AssertDealerAccountOnly(h, d);

        var everything = await EverythingAsync(d.TenantId);
        foreach (var secret in new[] { d.Key, to, ApiFactory.SendGridParentApiKey })
            Assert.DoesNotContain(secret, string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(d.Key, everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Own_domain_records_are_read_from_the_dealer_account()
    {
        // Staff console Task 15: the read uses the dealer's own key, never the parent key; refused before the account is connected.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var read = $"/ops/tenants/{d.TenantId}/onboarding/email/own-domain";
        Assert.Equal(SendGridAdoption.NotConnected, ReasonCode(await SendAsync(h, HttpMethod.Get, read, null, HttpStatusCode.Conflict, ProvisioningFailed)));
        await ConnectAsync(h, d);
        await ActAsync(h, d.TenantId, "own-domain", new { domain = "fakemotors-dealer-read.example" });
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        var versions = await StepVersionsAsync(d.TenantId);
        var provisioned = await ProvisionAuditCountAsync(d.TenantId);
        var records = await SendAsync(h, HttpMethod.Get, read);
        Assert.Equal("fakemotors-dealer-read.example", records.GetProperty("domain").GetString());
        Assert.NotEmpty(records.GetProperty("dnsRecords").EnumerateArray());
        AssertDealerAccountOnly(h, d);
        Assert.Empty(Writes(h));
        // Nothing in onboarding moved and no provisioning action was recorded (reading the key is audited as any key read).
        Assert.Equal(versions, await StepVersionsAsync(d.TenantId));
        Assert.Equal(provisioned, await ProvisionAuditCountAsync(d.TenantId));

        // SendGrid refuses the key (401): the read says so and changes nothing, not even the connection's status or last error.
        var before = await ConnectionAsync(d);
        h.SendGrid.Intercept = seen => seen.Uri.AbsolutePath.StartsWith("/v3/whitelabel/domains", StringComparison.Ordinal)
            ? FakeSendGridProvisioning.Error(HttpStatusCode.Unauthorized)
            : null;
        var refused = await SendAsync(h, HttpMethod.Get, read, null, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(SendGridAdoption.AuthFailedCode, ReasonCode(refused));
        var after = await ConnectionAsync(d);
        Assert.Equal((before.Status, before.LastError, Convert.ToBase64String(before.RowVersion)), (after.Status, after.LastError, Convert.ToBase64String(after.RowVersion)));
        Assert.Equal(versions, await StepVersionsAsync(d.TenantId));
        Assert.Equal(provisioned, await ProvisionAuditCountAsync(d.TenantId));
    }

    private async Task<string> StepVersionsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking().OrderBy(o => o.Id).Select(o => new { o.Id, o.RowVersion }).ToListAsync();
        return string.Join(",", rows.Select(r => r.Id + ":" + Convert.ToBase64String(r.RowVersion)));
    }

    private async Task<object?> ProvisionAuditCountAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (await Db.QueryAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:ProvisionEmail'", ("@t", tenantId)))[0][0];
    }

    [Fact]
    public async Task A_full_plan_whose_single_webhook_is_on_our_host_names_it_as_ours()
    {
        // Staff console Task 15 review (m2): the plan-full path, its one webhook on DealerDynamo's host under another connection's key and
        // nothing recorded for this connection: the refusal's hosts mark it ours.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        d.Account.MaxWebhooks = 1;
        var otherKey = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        h.SendGrid.AddDealerWebhook(d.Account, ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(otherKey));
        var refused = await ConnectAsync(h, d, expected: HttpStatusCode.Conflict);
        Assert.Equal(SendGridAdoption.WebhooksWouldBeReplaced, ReasonCode(refused));
        var host = Assert.Single(refused.GetProperty("webhookHosts").EnumerateArray());
        Assert.Equal((new Uri(ApiFactory.WebhooksPublicBaseUrl).Host, true), (host.GetProperty("host").GetString(), host.GetProperty("ours").GetBoolean()));
        Assert.DoesNotContain(otherKey, _seen.Last(), StringComparison.Ordinal);
        Assert.Empty(Writes(h));
    }

    [Fact]
    public async Task Event_webhook_verifies_with_dealer_public_key()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        var ours = Ours(d);
        var routeKey = (await ActiveKeyAsync(h, d))!;

        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, routeKey, ours.Key!));
        var (stranger, _) = FakeSendGrid.NewEventKey();
        Assert.Equal(HttpStatusCode.NotFound, await PostEventsAsync(h, routeKey, stranger));
        // The dealer's other webhook's key (another system's) does not verify either.
        var theirs = h.SendGrid.AddDealerWebhook(d.Account, ForeignHook, signed: true);
        Assert.Equal(HttpStatusCode.NotFound, await PostEventsAsync(h, routeKey, theirs.Key!));
    }

    [Fact]
    public async Task Bounce_clear_uses_dealer_key()
    {
        // No platform parent key on this host: the dealer's account never needs it.
        var h = await HostAsync(parentKey: false);
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        var address = $"bounced-{Guid.NewGuid():N}@example.com";
        var sync = h.Services.GetRequiredService<ISuppressionSync>();

        await sync.OnBounceClearedAsync(d.TenantId, address, default);
        var cleared = Assert.Single(h.Fake.Requests);
        Assert.Equal((HttpMethod.Delete, "/v3/suppression/bounces/" + Uri.EscapeDataString(address)), (cleared.Method, cleared.Uri.AbsolutePath));
        Assert.Equal(("Bearer " + d.Key, (string?)null), (cleared.Authorization, cleared.OnBehalfOf));

        await sync.OnOptInAsync(d.TenantId, address, default);
        Assert.Equal(["/v3/asm/suppressions/global/" + Uri.EscapeDataString(address), "/v3/suppression/bounces/" + Uri.EscapeDataString(address)],
            h.Fake.Requests.Skip(1).Select(r => r.Uri.AbsolutePath).ToList());
        AssertDealerAccountOnly(h, d);
        Assert.DoesNotContain(address, string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(d.Key, string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconciler_flags_changed_event_webhook()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-rec.example");
        await SignOffAsync(h, d);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));

        // In place: the reconciler reads only, and leaves everything as it is.
        var writes = Writes(h).Count;
        await ReconcileAsync(h, d.TenantId);
        Assert.Equal((OnboardingStepStatus.Done, (string?)null),
            ((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.Status,
                (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError));
        Assert.Equal(writes, Writes(h).Count);

        // The dealer points our webhook elsewhere: webhooks-changed, and email leaves Live. Nothing is repaired by itself.
        var ours = Ours(d);
        var url = ours.Url;
        lock (d.Account)
            ours.Url = ForeignHook;
        await ReconcileAsync(h, d.TenantId);
        var step = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, "webhooks-changed"), (step.Status, step.LastError));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(writes, Writes(h).Count);
        AssertDealerAccountOnly(h, d);

        // Re-running connect repairs it (the webhook is ours by its id: updated in place, nothing added) and email is Live again.
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath((await ActiveKeyAsync(h, d))!), Ours(d).Url);
        Assert.Single(Hooks(d));
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.NotEqual(url, Ours(d).Url);

        // Signing turned off (or its key changed) is drift too.
        lock (d.Account)
            Ours(d).Signed = false;
        await ReconcileAsync(h, d.TenantId);
        Assert.Equal("webhooks-changed", (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError);
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
    }

    // ---- failure paths of the write ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Failed_webhook_update_marks_nothing_and_a_retry_adds_exactly_one()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        h.SendGrid.AddDealerWebhook(d.Account, ForeignHook);
        // SendGrid refuses the settings update of the webhook we just created.
        h.SendGrid.Intercept = seen => seen.Method == HttpMethod.Patch && seen.Uri.AbsolutePath.StartsWith("/v3/user/webhooks/event/settings/fake-webhook-", StringComparison.Ordinal)
            ? FakeSendGridProvisioning.Error(HttpStatusCode.BadRequest)
            : null;

        var keyBefore = await ActiveKeyAsync(h, d);
        var failed = await ConnectAsync(h, d, expected: HttpStatusCode.UnprocessableEntity);
        Assert.Equal("sendgrid-http-400", ReasonCode(failed));
        // Nothing promoted: the connection's route key is the one it had.
        Assert.Equal(keyBefore, await ActiveKeyAsync(h, d));
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))?.Status);
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))?.Status);
        // The webhook we created stays disabled (no events sent anywhere yet), and is remembered by its id.
        var created = Assert.Single(Hooks(d), w => w.Url != ForeignHook);
        Assert.False(created.Enabled);
        Assert.Equal(created.Id, ConfigValue(await ConnectionAsync(d), "eventWebhookId"));
        Assert.DoesNotContain("(fake error text)", await EverythingAsync(d.TenantId), StringComparison.Ordinal);

        // The retry reuses it: exactly one webhook of ours, Done.
        h.SendGrid.Intercept = null;
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(2, Hooks(d).Count);
        Assert.Equal(created.Id, Ours(d).Id);
        Assert.True(Ours(d).Enabled && Ours(d).Signed);
        Assert.Single(Writes(h), r => r.Method == HttpMethod.Post);
        AssertDealerAccountOnly(h, d);
    }

    [Fact]
    public async Task Provider_updated_but_our_transaction_failed_then_a_retry_repairs()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var adoption = h.Services.GetRequiredService<SendGridAdoption>();
        adoption.BeforeRecord = () => throw new InvalidOperationException("test: the record transaction fails");
        try
        {
            await ActAsync(h, d.TenantId, "adopt", new { replaceWebhook = false }, HttpStatusCode.InternalServerError);
        }
        finally
        {
            adoption.BeforeRecord = null;
        }
        // SendGrid has our signed webhook; our record does not say so.
        var ours = Ours(d);
        Assert.True(ours.Enabled && ours.Signed);
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))?.Status);
        Assert.False(OnboardingService.IsAdopted((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))?.ConfigJson));

        // The retry finds everything in place at SendGrid and only records it: no write in the dealer's account.
        var writes = Writes(h).Count;
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(writes, Writes(h).Count);
        Assert.Single(Hooks(d));
        Assert.Equal(ours.PublicKey, ConfigValue(await ConnectionAsync(d), "eventWebhookPublicKey"));
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath((await ActiveKeyAsync(h, d))!), ours.Url);
        Assert.True(OnboardingService.IsAdopted((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.ConfigJson));
        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, (await ActiveKeyAsync(h, d))!, ours.Key!));
    }

    [Fact]
    public async Task Connect_refuses_without_the_entitlement_or_a_verified_key()
    {
        var h = await HostAsync();
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Sgn");
        Assert.Equal("not-dealer-owned", ReasonCode(await ActAsync(h, tenantId, "adopt", new { }, HttpStatusCode.Conflict, ProvisioningFailed)));
        await GrantDealerOwnedAsync(tenantId);
        Assert.Equal("dealer-connection-missing", ReasonCode(await ActAsync(h, tenantId, "adopt", new { }, HttpStatusCode.Conflict, ProvisioningFailed)));
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections", new { provider = "SendGrid", channel = "Email", ownership = "Dealer" },
            HttpStatusCode.Created);
        Assert.Equal("dealer-keys-not-verified", ReasonCode(await ActAsync(h, tenantId, "adopt", new { }, HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Empty(h.Fake.Requests);

        // Impersonating, the route is refused outright.
        var request = new HttpRequestMessage(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/adopt") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("X-Impersonate-Tenant", tenantId.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Op.Client.SendAsync(request)).StatusCode);
    }

    // ---- fix round 1 ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Webhook_create_forbidden_is_reported_and_nothing_is_promoted()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        h.SendGrid.AddDealerWebhook(d.Account, ForeignHook);
        // No published API-key scope governs adding a webhook: this key may not (SendGrid answers 403 at the time).
        d.Account.AllowWebhookCreate = false;
        var keyBefore = await ActiveKeyAsync(h, d);

        var refused = await ConnectAsync(h, d, expected: HttpStatusCode.UnprocessableEntity);
        Assert.Equal(SendGridAdoption.WebhookCreateForbidden, ReasonCode(refused));
        Assert.Equal(keyBefore, await ActiveKeyAsync(h, d));
        Assert.Equal(ForeignHook, Assert.Single(Hooks(d)).Url);
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))?.Status);
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))?.Status);
        Assert.Equal(["POST /v3/user/webhooks/event/settings"], Writes(h).Select(r => r.Method.Method + " " + r.Uri.AbsolutePath).ToList());
        // The connection stays usable (a 403 is not a revoked key), and the Ops row records the code.
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        Assert.Contains("failed:" + SendGridAdoption.WebhookCreateForbidden, await EverythingAsync(d.TenantId), StringComparison.Ordinal);

        d.Account.AllowWebhookCreate = true;
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(2, Hooks(d).Count);
    }

    [Fact]
    public async Task Global_suppression_delete_forbidden_is_reported_not_looped()
    {
        var h = await HostAsync(parentKey: false);
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        d.Account.AllowGlobalSuppressionDelete = false;
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        var address = $"reoptin-{Guid.NewGuid():N}@example.com";
        var sync = h.Services.GetRequiredService<ISuppressionSync>();

        // Re-opt-in: the global unsubscribe delete is refused; the bounce is still cleared; the event is reported failed with a distinct,
        // non-transient code (the consumer host's bounded retries, then parking), never as done.
        var failed = await Assert.ThrowsAsync<SendGridSuppressionSyncException>(() => sync.OnOptInAsync(d.TenantId, address, default));
        Assert.Equal(SendGridSuppressionSync.SuppressionForbidden, failed.Code);
        Assert.Equal(d.ConnectionId, failed.ConnectionId);
        Assert.False(DealerPlatform.Messaging.Consumers.ConsumerHost.IsTransient(failed));
        Assert.Equal(["/v3/asm/suppressions/global/" + Uri.EscapeDataString(address), "/v3/suppression/bounces/" + Uri.EscapeDataString(address)],
            h.Fake.Requests.Select(r => r.Uri.AbsolutePath).ToList());
        // One attempt per delivery: a second delivery tries once more and fails the same way (no loop inside the sync).
        await Assert.ThrowsAsync<SendGridSuppressionSyncException>(() => sync.OnOptInAsync(d.TenantId, address, default));
        Assert.Equal(4, h.Fake.Requests.Count);
        AssertDealerAccountOnly(h, d);

        // A staff bounce clear (bounces only) is unaffected.
        await sync.OnBounceClearedAsync(d.TenantId, address, default);
        var logs = string.Join("\n", _api.Logs.Entries.Select(e => e.AllText));
        Assert.Contains(SendGridSuppressionSync.SuppressionForbidden, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(address, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(d.Key, logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_refuses_an_EU_region_account()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h, region: "Eu");
        Assert.Equal(SendGridAdoption.RegionNotSupported, ReasonCode(await ConnectAsync(h, d, expected: HttpStatusCode.Conflict)));
        // The EU key is never sent to the global API.
        Assert.Empty(h.Fake.Requests);
        Assert.Null(await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain));
    }

    [Fact]
    public async Task Revoked_key_marks_the_connection_auth_failed_but_a_forbidden_one_does_not()
    {
        var h = await HostAsync();
        var revoked = await DealerAsync(h);
        var narrow = await DealerAsync(h, userId: 8103);
        h.SendGrid.Intercept = seen => seen.Uri.AbsolutePath == SendGridAdoption.AllPath
            ? FakeSendGridProvisioning.Error(seen.Authorization == "Bearer " + revoked.Key ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden)
            : null;

        // 401: unambiguous. The connection is marked AuthFailed so sends stop with that reason.
        Assert.Equal(SendGridAdoption.AuthFailedCode, ReasonCode(await ConnectAsync(h, revoked, expected: HttpStatusCode.BadGateway)));
        var row = await ConnectionAsync(revoked);
        Assert.Equal((ProviderConnectionStatus.AuthFailed, SendGridAdoption.AuthFailedCode), (row.Status, row.LastError));

        // 403: it can mean a missing scope; the connection is left Active.
        Assert.Equal(SendGridAdoption.AuthFailedCode, ReasonCode(await ConnectAsync(h, narrow, expected: HttpStatusCode.BadGateway)));
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(narrow)).Status);
        Assert.DoesNotContain(revoked.Key, await EverythingAsync(revoked.TenantId), StringComparison.Ordinal);
    }

    private async Task<ProviderResolution> ResolveAsync(Host h, Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await h.Services.GetRequiredService<IMessagingProviderResolver>().ResolveAsync(db, tenantId, rooftopId, ContactChannel.Email, default);
    }

    [Fact]
    public async Task ChannelLive_dealer_owned_rooftop_needs_its_own_domain()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-a-live.example");
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await new OnboardingService(h.Services.GetRequiredService<IFieldEncryptor>()).SetAsync(db, d.TenantId,
                OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend, OnboardingStepStatus.Done, null, null, "test", default));
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/email-group/live", new { status = "Done", reason = "Own domain live" });

        // The whole EmailGroup track is Done, but rooftop B has no domain of its own and the group has none: B is not live, and the gate says
        // so (channel-not-live) instead of a send failing for lack of a sender. A is live on its own domain.
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopB));
        Assert.Equal(SendGateReasons.ChannelNotLive, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopB)).Reason);
        var ready = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, d.RooftopA));
        Assert.EndsWith("@fakemotors-a-live.example", ready.FromAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChannelLive_dealer_owned_group_domain_covers_every_rooftop()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(SendGateReasons.ChannelNotLive, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopB)).Reason);

        await OwnDomainLiveAsync(h, d, null, "fakegroup-live.example");
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        await SignOffAsync(h, d);
        foreach (var rooftop in new[] { d.RooftopA, d.RooftopB })
        {
            Assert.True(await LiveAsync(d.TenantId, rooftop));
            var ready = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, rooftop));
            Assert.EndsWith("@fakegroup-live.example", ready.FromAddress, StringComparison.Ordinal);
        }
    }

    // ---- review fix round 1 -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Dealer_rooftop_is_not_live_until_test_send_and_sign_off()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        var customerId = await CrmTestData.CustomerAsync(Sql, d.TenantId, "Test", "Recipient", emails: [to]);
        await Routing.AssignInboundAddressAsync(Sql, d.TenantId, d.RooftopA, "Email", $"crm-{Guid.NewGuid():N}@inbound.dealer.example", "crm");

        // Nothing runs ahead of connecting the dealer's account.
        Assert.Equal(SendGridAdoption.NotConnected, ReasonCode(await ActAsync(h, d.TenantId, "own-domain", new { rooftopId = d.RooftopA, domain = "fakemotors-gate.example" },
            HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Equal(SendGridAdoption.NotConnected, ReasonCode(await ActAsync(h, d.TenantId, "own-domain/verify", new { rooftopId = d.RooftopA },
            HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Equal(SendGridAdoption.NotConnected, ReasonCode(await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to },
            HttpStatusCode.Conflict, ProvisioningFailed)));
        Assert.Empty(h.Fake.Requests);

        await ConnectAsync(h, d);
        // The test email needs the rooftop's own domain (it goes from it, with the dealer's key).
        Assert.Equal(SendGridProvisioning.OwnDomainRequired, ReasonCode(await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to },
            HttpStatusCode.Conflict, ProvisioningFailed)));
        var domain = await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-gate.example");
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));

        // The test email: exactly that message passes the gate, from the own domain with the dealer's key; the rooftop is still not live.
        var messageId = (await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to })).GetProperty("messageId").GetGuid();
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        var send = Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath);
        Assert.Equal(("Bearer " + d.Key, (string?)null), (send.Authorization, send.OnBehalfOf));
        Assert.EndsWith("@" + domain, JsonDocument.Parse(send.Body).RootElement.GetProperty("from").GetProperty("email").GetString(), StringComparison.Ordinal);
        Assert.Equal(SendGateReasons.ChannelNotLive, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopA)).Reason);

        // Delivered: the reconciler makes test-send Done; still not live without the operator's sign-off.
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == messageId)).DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, d.TenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!.Status);
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(SendGateReasons.ChannelNotLive, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopA)).Reason);

        await SetLiveAsync(h, d, "Done");
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, d.RooftopA));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopB));
        Assert.NotEqual(Guid.Empty, customerId);
    }

    [Fact]
    public async Task Dealer_owned_steps_do_not_need_the_shared_parent_domain()
    {
        // Final review B9: the own-domain steps and the test email of a dealer-owned channel never use the platform's shared parent domain, so
        // they run without it configured.
        var h = await HostAsync(sharedParentDomain: false);
        var d = await DealerAsync(h);
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        await CrmTestData.CustomerAsync(Sql, d.TenantId, "Test", "Recipient", emails: [to]);
        await Routing.AssignInboundAddressAsync(Sql, d.TenantId, d.RooftopA, "Email", $"crm-{Guid.NewGuid():N}@inbound.dealer.example", "crm");
        await ConnectAsync(h, d);

        var domain = await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-noparent.example");
        var messageId = (await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to })).GetProperty("messageId").GetGuid();
        Assert.NotEqual(Guid.Empty, messageId);
        Assert.EndsWith("@" + domain, await SenderAsync(d.TenantId, d.RooftopA), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Managed_era_done_steps_do_not_count_in_dealer_mode()
    {
        var h = await HostAsync();
        // A tenant whose whole EmailGroup track is Done from managed mode (no adopted marker), and the rooftop's own-domain track Done.
        var d = await DealerAsync(h, keepOnboarding: true);
        var onboarding = new OnboardingService(h.Services.GetRequiredService<IFieldEncryptor>());
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            Assert.Equal(OnboardingSteps.For(OnboardingTrack.EmailGroup).Count,
                await db.Set<MessagingOnboarding>().CountAsync(o => o.Track == OnboardingTrack.EmailGroup && o.Status == OnboardingStepStatus.Done));
            foreach (var step in OnboardingSteps.For(OnboardingTrack.EmailRooftopDomain))
                Assert.IsType<OnboardingWriteResult.Ok>(await onboarding.SetAsync(db, d.TenantId, OnboardingTrack.EmailRooftopDomain, d.RooftopA, step,
                    OnboardingStepStatus.Done, step == OnboardingSteps.DomainRequested ? "fakemotors-era.example" : null, null, "test", default));
        }

        // Dealer-owned now: the managed-era connect steps do not count, so nothing is live and the gate says so.
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(SendGateReasons.ChannelNotLive, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopA)).Reason);
        // Own-domain steps refuse too until the dealer's account is connected.
        Assert.Equal(SendGridAdoption.NotConnected, ReasonCode(await ActAsync(h, d.TenantId, "own-domain/verify", new { rooftopId = d.RooftopA },
            HttpStatusCode.Conflict, ProvisioningFailed)));

        // Final review B3 (ruling R15): connecting over managed-era progress is refused before any provider call, so the managed-era track can
        // never count as the dealer's account's (it would be live at once, with senders on a domain this account never authenticated).
        var refused = await ConnectAsync(h, d, replaceWebhook: true, expected: HttpStatusCode.Conflict);
        Assert.Equal(TwilioAdoption.ModeSwitchNotSupported, ReasonCode(refused));
        Assert.Empty(h.Fake.Requests);
        Assert.Empty(Hooks(d));
        Assert.False(OnboardingService.IsAdopted((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))!.ConfigJson));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopB));
    }

    [Fact]
    public async Task Connect_refuses_steps_adopted_for_another_sendgrid_account()
    {
        // Final review B3: the group was connected to one SendGrid account; a replacement connection for a DIFFERENT account must not inherit
        // that account's adopted steps.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            var row = await db.Set<MessagingOnboarding>().SingleAsync(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null && o.Step == OnboardingSteps.Subuser);
            row.ProviderRef = "999999"; // as if adopted for another account
            await db.SaveChangesAsync();
        }
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        Assert.Equal(TwilioAdoption.ModeSwitchNotSupported, ReasonCode(await ConnectAsync(h, d, replaceWebhook: true, expected: HttpStatusCode.Conflict)));
        Assert.Empty(h.Fake.Requests);
    }

    [Fact]
    public async Task Connect_warns_before_taking_over_another_connections_webhook()
    {
        // Final review B4: our recorded webhook now carries our host with another DealerDynamo connection's route key. Re-running connect needs
        // consent and names the host only.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        var otherKey = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var hook = Ours(d);
        var otherUrl = ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(otherKey);
        lock (d.Account)
            hook.Url = otherUrl;
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }

        var refused = await ConnectAsync(h, d, expected: HttpStatusCode.Conflict);
        Assert.Equal(SendGridAdoption.WebhooksWouldBeReplaced, ReasonCode(refused));
        Assert.Contains("hooks.dealer.example", refused.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        var ours = Assert.Single(refused.GetProperty("webhookHosts").EnumerateArray());
        Assert.Equal(("hooks.dealer.example", true), (ours.GetProperty("host").GetString(), ours.GetProperty("ours").GetBoolean()));
        Assert.DoesNotContain(otherKey, _seen.Last(), StringComparison.Ordinal);
        Assert.Empty(Writes(h));
        Assert.Equal(otherUrl, hook.Url);

        await ConnectAsync(h, d, replaceWebhook: true);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath((await ActiveKeyAsync(h, d))!), Ours(d).Url);
    }

    [Fact]
    public async Task Reconciler_401_marks_auth_failed_and_recovers_after_a_key_put()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-401.example");
        await SignOffAsync(h, d);
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, d.RooftopA));

        // The dealer revokes the key: SendGrid answers 401. The connection is marked AuthFailed (sends stop with that reason); the step keeps Done
        // with the code.
        h.SendGrid.DealerAccounts.TryRemove(d.Key, out _);
        await ReconcileAsync(h, d.TenantId);
        var row = await ConnectionAsync(d);
        Assert.Equal((ProviderConnectionStatus.AuthFailed, SendGridAdoption.AuthFailedCode), (row.Status, row.LastError));
        var step = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, SendGridAdoption.AuthFailedCode), (step.Status, step.LastError));
        // Sends stop: the group's only connection is AuthFailed (the resolver reports a group connection that is not Active as no-connection,
        // as it does in managed mode; the connection's status and LastError carry the reason).
        Assert.Equal(SendGateReasons.NoConnection, Assert.IsType<ProviderResolution.Blocked>(await ResolveAsync(h, d.TenantId, d.RooftopA)).Reason);

        // A new key of the same account, verified through the key PUT: the connection is Active again, and the next reconcile clears the step.
        const string newKey = "fake-dealer-sendgrid-adopt-key-renewed-0001";
        h.SendGrid.DealerAccounts[newKey] = d.Account;
        await RawAsync(h, HttpMethod.Put, $"/ops/tenants/{d.TenantId}/connections/{d.ConnectionId}/secret", new { credentials = new { sendGridApiKey = newKey } },
            HttpStatusCode.NoContent, ifMatch: "\"" + Convert.ToBase64String(row.RowVersion) + "\"");
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        await ReconcileAsync(h, d.TenantId);
        step = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, d.RooftopA));
        Assert.DoesNotContain(newKey, await EverythingAsync(d.TenantId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconciler_403_records_forbidden_keeps_live_and_clears()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await ConnectAsync(h, d);
        await OwnDomainLiveAsync(h, d, d.RooftopA, "fakemotors-403.example");
        await SignOffAsync(h, d);
        var webhookPath = SendGridAdoption.WebhookPath(Ours(d).Id);
        h.SendGrid.Intercept = seen => seen.Method == HttpMethod.Get && seen.Uri.AbsolutePath == webhookPath ? FakeSendGridProvisioning.Error(HttpStatusCode.Forbidden) : null;

        await ReconcileAsync(h, d.TenantId);
        var step = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, SendGridAdoption.ForbiddenCode), (step.Status, step.LastError));
        // A single refusal of a read-only check takes nothing down.
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(h, d.TenantId, d.RooftopA));

        // Still polled: the next clean check clears it by itself.
        h.SendGrid.Intercept = null;
        await ReconcileAsync(h, d.TenantId);
        Assert.Null((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError);
    }

    [Fact]
    public async Task Pending_promotion_completes_through_the_reconciler_in_dealer_mode()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var adoption = h.Services.GetRequiredService<SendGridAdoption>();
        adoption.BeforePromote = _ => throw new InvalidOperationException("test: the promotion fails");
        try
        {
            Assert.Equal(WebhookPromotion.PendingCode, ReasonCode(await ConnectAsync(h, d, expected: HttpStatusCode.Conflict)));
        }
        finally
        {
            adoption.BeforePromote = null;
        }
        var pending = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, WebhookPromotion.PendingCode), (pending.Status, pending.LastError));
        Assert.NotEqual(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))?.Status);
        var oldKey = await ActiveKeyAsync(h, d);
        Assert.NotEqual(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(oldKey!), Ours(d).Url);

        // The reconciler promotes the staged key SendGrid carries and records the connect steps, both Done and adopted.
        var writes = Writes(h).Count;
        await ReconcileAsync(h, d.TenantId);
        var subdomain = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        var subuser = (await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null, Ours(d).Id), (subdomain.Status, subdomain.LastError, subdomain.ProviderRef));
        Assert.Equal((OnboardingStepStatus.Done, (string?)null, "8101"), (subuser.Status, subuser.LastError, subuser.ProviderRef));
        Assert.True(OnboardingService.IsAdopted(subdomain.ConfigJson) && OnboardingService.IsAdopted(subuser.ConfigJson));
        Assert.Null(WebhookPromotion.Read(subdomain.ConfigJson));
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath((await ActiveKeyAsync(h, d))!), Ours(d).Url);
        Assert.Equal(writes, Writes(h).Count);
        AssertDealerAccountOnly(h, d);

        // And it stays: the next reconcile finds the webhook in place; a repeat connect writes nothing.
        await ReconcileAsync(h, d.TenantId);
        Assert.Null((await StepAsync(d.TenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError);
        Assert.Equal("Done", (await ConnectAsync(h, d)).GetProperty("status").GetString());
        Assert.Equal(writes, Writes(h).Count);
    }

    [Fact]
    public async Task Forbidden_global_delete_does_not_block_the_other_accounts()
    {
        var h = await HostAsync(parentKey: false);
        var d = await DealerAsync(h);
        // A second dealer-owned account: rooftop B's own connection, whose key may delete global unsubscribes.
        const string otherKey = "fake-dealer-sendgrid-adopt-key-rooftop-b";
        h.SendGrid.AddDealerAccount(otherKey, 8199);
        var (created, createdResponse) = await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/connections",
            new { rooftopId = d.RooftopB, provider = "SendGrid", channel = "Email", ownership = "Dealer" }, HttpStatusCode.Created);
        var otherId = created.GetProperty("id").GetGuid();
        var (_, put) = await RawAsync(h, HttpMethod.Put, $"/ops/tenants/{d.TenantId}/connections/{otherId}/secret",
            new { credentials = new { sendGridApiKey = otherKey } }, HttpStatusCode.NoContent, ifMatch: ETag(createdResponse));
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/connections/{otherId}/status", new { status = "Active", reason = "Dealer key verified" },
            HttpStatusCode.NoContent, ifMatch: ETag(put));
        // The group's account (created first) may not delete global unsubscribes.
        d.Account.AllowGlobalSuppressionDelete = false;
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }

        var address = $"reoptin-{Guid.NewGuid():N}@example.com";
        var failed = await Assert.ThrowsAsync<SendGridSuppressionSyncException>(() => h.Services.GetRequiredService<ISuppressionSync>().OnOptInAsync(d.TenantId, address, default));
        Assert.Equal((SendGridSuppressionSync.SuppressionForbidden, d.ConnectionId), (failed.Code, failed.ConnectionId));
        // Both lists of both accounts were tried, each with its own key, before the one failure was raised.
        var global = "/v3/asm/suppressions/global/" + Uri.EscapeDataString(address);
        var bounces = "/v3/suppression/bounces/" + Uri.EscapeDataString(address);
        Assert.Equal([("Bearer " + d.Key, global), ("Bearer " + d.Key, bounces), ("Bearer " + otherKey, global), ("Bearer " + otherKey, bounces)],
            h.Fake.Requests.Select(r => (r.Authorization!, r.Uri.AbsolutePath)).ToList());
        Assert.All(h.Fake.Requests, r => Assert.Null(r.OnBehalfOf));
        // The code is logged with ids only.
        var logs = string.Join("\n", _api.Logs.Entries.Select(e => e.AllText));
        Assert.Contains(_api.Logs.Entries, e => e.AllText.Contains(SendGridSuppressionSync.SuppressionForbidden, StringComparison.Ordinal)
                                                && e.AllText.Contains(d.ConnectionId.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(address, logs, StringComparison.OrdinalIgnoreCase);
    }
}
