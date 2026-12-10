using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Messaging.Scheduling;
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
/// Plan 5 Task 8: bring-your-own Twilio. A dealer-owned SMS channel connects what the dealer's own account already has (a messaging service with
/// an approved US A2P campaign and its numbers) and creates nothing: the only change the platform makes in the dealer's account is the adopted
/// service's inbound URL and status callback. Sending, signed callbacks and the reconciler then work on the dealer's account SID with the dealer's
/// keys. Against the stateful <see cref="FakeTwilioProvisioning"/>; every SID, token, key and phone number here is obviously fake.
/// </summary>
[Collection("platform")]
public sealed class TwilioAdoptionTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ProvisioningFailed = "https://dealer-platform/errors/provisioning-failed";

    // Tokens in third-party webhook URLs: searched for in problem bodies and logs.
    private const string ForeignInbound = "https://crm.other-vendor.example/twilio/in?token=fake-hook-token-7777";
    private const string ForeignStatus = "https://status.other-vendor.example/cb?key=fake-hook-token-8888";

    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];
    private readonly List<string> _seen = [];
    private int _sends;

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync()
    {
        // Midday in the rooftops' zone, so quiet hours never defer a text.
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

    private sealed record Host(WebApplicationFactory<ApiEntryPoint> App, FakeTwilio Fake, FakeTwilioProvisioning Twilio, Operator Op)
    {
        public IServiceProvider Services => App.Services;
    }

    /// <summary>A dealer-owned tenant: its account at the fake, its verified, Active connection, and its rooftops.</summary>
    private sealed record Dealer(Guid TenantId, Guid RooftopA, Guid RooftopB, Guid ConnectionId, FakeTwilioProvisioning.Obj Account, string Token,
        string? KeySid, string? KeySecret)
    {
        public string AccountSid => Account.Sid;
    }

    private async Task<Host> HostAsync()
    {
        var twilio = new FakeTwilioProvisioning();
        var fake = new FakeTwilio { Provisioning = twilio };
        // Each send gets its own message SID.
        fake.Respond = _ => FakeTwilio.Json(HttpStatusCode.Created,
            FakeTwilio.MessageCreated("SMtest" + Interlocked.Increment(ref _sends).ToString("D26", System.Globalization.CultureInfo.InvariantCulture), segments: 1));
        var app = _api.WithWebHostBuilder(b =>
        {
            // The platform's parent account is configured (a dealer-owned tenant must never use it).
            b.UseSetting(MessagingProviders.TwilioParentAccountSidKey, FakeTwilioProvisioning.ParentSid);
            b.UseSetting(MessagingProviders.TwilioParentAuthTokenKey, FakeTwilioProvisioning.ParentToken);
            b.UseSetting(MessagingProviderOptions.ForceLoggingKey, "false");
            b.ConfigureTestServices(s => s.AddSingleton<IHttpClientFactory>(fake.Factory));
        });
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        return new Host(app, fake, twilio, op);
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
            + (response.StatusCode == HttpStatusCode.InternalServerError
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
        SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms/{action}", body, expected, problemType);

    private Task<JsonElement> AdoptServiceAsync(Host h, Dealer d, string serviceSid, bool replaceWebhooks = false, HttpStatusCode expected = HttpStatusCode.OK,
        Guid? rooftopId = null) =>
        ActAsync(h, d.TenantId, "adopt-service", new { rooftopId, messagingServiceSid = serviceSid, replaceWebhooks }, expected,
            expected == HttpStatusCode.OK ? null : ProvisioningFailed);

    private Task<JsonElement> AdoptNumberAsync(Host h, Dealer d, Guid rooftopId, string numberSid, HttpStatusCode expected = HttpStatusCode.OK) =>
        ActAsync(h, d.TenantId, "adopt-number", new { rooftopId, phoneNumberSid = numberSid }, expected, expected == HttpStatusCode.OK ? null : ProvisioningFailed);

    private static string ReasonCode(JsonElement problem) => problem.GetProperty("reasonCode").GetString()!;

    private static string ETag(HttpResponseMessage response) => response.Headers.ETag?.Tag ?? throw new InvalidOperationException("no ETag");

    private static string Basic(string user, string password) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));

    private static string Phone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A tenant whose SMS account is its own: <c>sms.included</c> and <c>sms.dealerOwnedAccount</c>, no onboarding rows, the dealer's account at the
    /// fake, and a dealer-owned connection created, verified (token, and an API key pair when <paramref name="apiKey"/>) and activated through the
    /// ops endpoints.
    /// </summary>
    private async Task<Dealer> DealerAsync(Host h, bool apiKey = false)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Adopt");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Sms);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new DealerPlatform.Data.Platform.TenantSetting { TenantId = tenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = "America/New_York" });
            await db.SaveChangesAsync();
        }
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using (var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString))
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.GrantAsync(ops, tenantId, null, EntitlementKeys.SmsDealerOwnedAccount, "true",
                CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", default));

        var account = h.Twilio.AddAccount("fake-dealer-adopt-account");
        var token = account.Fields["auth_token"];
        var (keySid, keySecret) = apiKey ? h.Twilio.AddApiKey(account.Sid) : (null, null);
        var (created, createdResponse) = await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections",
            new { provider = "Twilio", channel = "Sms", ownership = "Dealer", config = new { accountSid = account.Sid } }, HttpStatusCode.Created);
        var connectionId = created.GetProperty("id").GetGuid();
        var (_, put) = await RawAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{connectionId}/secret",
            new { credentials = new { twilioAuthToken = token, twilioApiKeySid = keySid, twilioApiKeySecret = keySecret } }, HttpStatusCode.NoContent,
            ifMatch: ETag(createdResponse));
        await RawAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/connections/{connectionId}/status", new { status = "Active", reason = "Dealer keys verified" },
            HttpStatusCode.NoContent, ifMatch: ETag(put));
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }
        return new Dealer(tenantId, a, b, connectionId, account, token, keySid, keySecret);
    }

    /// <summary>The dealer's ready service: an approved campaign and <paramref name="numbers"/> numbers in its pool.</summary>
    private static (FakeTwilioProvisioning.Obj Service, FakeTwilioProvisioning.Obj Campaign, List<FakeTwilioProvisioning.Obj> Numbers) ReadyService(
        Host h, Dealer d, int numbers = 2, string? inbound = null, string? status = null, string campaignStatus = "VERIFIED")
    {
        var service = h.Twilio.AddService(d.AccountSid, "Dealer's own texting", inbound, status);
        var campaign = h.Twilio.AddCampaign(service.Sid, campaignStatus);
        var added = Enumerable.Range(0, numbers).Select(_ => h.Twilio.AddNumber(d.AccountSid, Phone(), service.Sid)).ToList();
        return (service, campaign, added);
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

    private List<FakeTwilio.Seen> Writes(Host h) => h.Fake.Requests.Where(r => r.Method != HttpMethod.Get).ToList();

    private async Task ReconcileAsync(Host h, Guid tenantId)
    {
        var sp = h.Services;
        var handler = new OnboardingReconcilerJobHandler(sp.GetRequiredService<TwilioProvisioningClient>(), sp.GetRequiredService<ConnectionSecretReader>(),
            sp.GetRequiredService<OnboardingService>(), sp.GetRequiredService<ProviderConnectionService>(), _api.Time,
            sp.GetRequiredService<ILogger<OnboardingReconcilerJobHandler>>(), routes: sp.GetRequiredService<ProviderWebhookRouteService>(),
            webhooksPublicBaseUrl: ApiFactory.WebhooksPublicBaseUrl);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.OnboardingReconcileJob, tenantId, 1, Guid.NewGuid()), db, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<bool> LiveAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await new ChannelLiveStatus().IsLiveAsync(db, tenantId, rooftopId, ContactChannel.Sms, default);
    }

    private async Task<Guid> ConsentedCustomerAsync(Guid tenantId, string phone)
    {
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Adopt", "Recipient", phones: [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn, Source = "test",
            CapturedAt = _api.Time.GetUtcNow().UtcDateTime.AddDays(-1), Basis = ConsentBasis.Verbal, CapturedBy = ConsentCapturedBy.Dealer,
        });
        await db.SaveChangesAsync();
        return customerId;
    }

    private async Task<HttpResponseMessage> PostTwilioAsync(Host h, string pathAndQuery, string authToken, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, pathAndQuery) { Content = new FormUrlEncodedContent(form) };
        request.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, TwilioSignature.Compute(authToken, ApiFactory.WebhooksPublicBaseUrl + pathAndQuery, form));
        var client = h.App.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        return await client.SendAsync(request);
    }

    /// <summary>Service adopted, the rooftop's number adopted, the carrier opt-out confirmed: ready for the test text.</summary>
    private async Task<(FakeTwilioProvisioning.Obj Service, FakeTwilioProvisioning.Obj Number)> AdoptedAsync(Host h, Dealer d)
    {
        var (service, _, numbers) = ReadyService(h, d, numbers: 1);
        await AdoptServiceAsync(h, d, service.Sid);
        await AdoptNumberAsync(h, d, d.RooftopA, numbers[0].Sid);
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/sms-brand/carrier-optout", new { status = "Done", reason = "Opt-out handling verified" });
        return (service, numbers[0]);
    }

    /// <summary>Queues the onboarding test text and sends it as the Workers would: the request Twilio saw.</summary>
    private async Task<(Guid MessageId, FakeTwilio.Seen Send)> TestSendAsync(Host h, Dealer d, string to)
    {
        var messageId = (await ActAsync(h, d.TenantId, "test-send", new { rooftopId = d.RooftopA, to })).GetProperty("messageId").GetGuid();
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        return (messageId, h.Fake.Requests.Last(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/Messages.json", StringComparison.Ordinal)));
    }

    // ---- the brief's tests -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task List_shows_services_numbers_and_campaign_status()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (ready, campaign, numbers) = ReadyService(h, d, numbers: 2, inbound: ForeignInbound);
        var bare = h.Twilio.AddService(d.AccountSid, "No campaign yet", statusCallback: ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/fake-path-marker/status");
        var pending = h.Twilio.AddService(d.AccountSid, "Campaign in review");
        h.Twilio.AddCampaign(pending.Sid, "IN_PROGRESS");
        // Another account's service is not the dealer's to see.
        var other = h.Twilio.AddAccount("fake-other-account");
        h.Twilio.AddService(other.Sid, "Someone else's");

        var list = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding/sms/adoption");
        Assert.False(list.GetProperty("truncated").GetBoolean());
        var services = list.GetProperty("services").EnumerateArray().ToDictionary(s => s.GetProperty("sid").GetString()!);
        Assert.Equal(new[] { ready.Sid, bare.Sid, pending.Sid }.Order(StringComparer.Ordinal), services.Keys.Order(StringComparer.Ordinal));

        var first = services[ready.Sid];
        Assert.Equal("Dealer's own texting", first.GetProperty("friendlyName").GetString());
        Assert.Equal("VERIFIED", first.GetProperty("campaignStatus").GetString());
        Assert.Equal(campaign.Sid, first.GetProperty("campaignSid").GetString());
        Assert.Equal(numbers.Select(n => (n.Sid, n.Fields["phone_number"])).Order(),
            first.GetProperty("numbers").EnumerateArray().Select(n => (n.GetProperty("sid").GetString()!, n.GetProperty("e164").GetString()!)).Order());
        // Webhooks by host name only, and whether each is already ours: never a URL (another system's token can be in it).
        Assert.Equal(("crm.other-vendor.example", false), (first.GetProperty("inboundRequestHost").GetString(), first.GetProperty("inboundIsOurs").GetBoolean()));
        Assert.Equal((JsonValueKind.Null, false), (first.GetProperty("statusCallbackHost").ValueKind, first.GetProperty("statusIsOurs").GetBoolean()));
        Assert.Equal((new Uri(ApiFactory.WebhooksPublicBaseUrl).Host, true),
            (services[bare.Sid].GetProperty("statusCallbackHost").GetString(), services[bare.Sid].GetProperty("statusIsOurs").GetBoolean()));
        Assert.False(first.TryGetProperty("inboundRequestUrl", out _));
        var body = _seen.Last();
        foreach (var fragment in new[] { "fake-hook-token", "/twilio/in", "token=", "fake-path-marker", "/webhooks/twilio/" })
            Assert.DoesNotContain(fragment, body, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, services[bare.Sid].GetProperty("campaignStatus").ValueKind);
        Assert.Empty(services[bare.Sid].GetProperty("numbers").EnumerateArray());
        Assert.Equal("IN_PROGRESS", services[pending.Sid].GetProperty("campaignStatus").GetString());

        // Read with the dealer's own credentials only; nothing written anywhere.
        Assert.NotEmpty(h.Fake.Requests);
        Assert.All(h.Fake.Requests, r => Assert.Equal(Basic(d.AccountSid, d.Token), r.Authorization));
        Assert.All(h.Fake.Requests, r => Assert.Equal("messaging.twilio.com", r.Uri.Host));
        Assert.Empty(Writes(h));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(numbers[0].Fields["phone_number"], StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_reads_every_page_up_to_the_cap()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var service = h.Twilio.AddService(d.AccountSid, "Many numbers");
        h.Twilio.AddCampaign(service.Sid, "VERIFIED");
        for (var i = 0; i < 120; i++)
            h.Twilio.AddNumber(d.AccountSid, Phone(), service.Sid);

        var list = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding/sms/adoption");
        Assert.Equal(120, list.GetProperty("services")[0].GetProperty("numbers").GetArrayLength());
        Assert.False(list.GetProperty("truncated").GetBoolean());
        // Followed Twilio's next-page links (more than one page was read).
        Assert.True(h.Fake.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/PhoneNumbers", StringComparison.Ordinal)) > 1);

        for (var i = 0; i < TwilioAdoption.MaxNumbersPerService; i++)
            h.Twilio.AddNumber(d.AccountSid, Phone(), service.Sid);
        list = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding/sms/adoption");
        Assert.True(list.GetProperty("truncated").GetBoolean());
        Assert.Equal(TwilioAdoption.MaxNumbersPerService, list.GetProperty("services")[0].GetProperty("numbers").GetArrayLength());
    }

    [Fact]
    public async Task List_takes_no_lock_so_adoption_runs_while_a_list_is_held_open()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, _) = ReadyService(h, d);
        using var listHeld = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = 0;
        // The list's first read of a service's numbers waits until released (the adoption's own reads go straight through).
        h.Twilio.Intercept = seen =>
        {
            if (seen.Method == HttpMethod.Get && seen.Uri.AbsolutePath.EndsWith("/PhoneNumbers", StringComparison.Ordinal) && Interlocked.Exchange(ref held, 1) == 0)
            {
                listHeld.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(60)));
            }
            return null;
        };

        var list = Task.Run(() => SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding/sms/adoption"));
        Assert.True(listHeld.Wait(TimeSpan.FromSeconds(60)), "the list reached the fake");
        // While the list is in flight: the adoption takes the provisioning lock, re-reads the service, campaign and numbers itself, and succeeds.
        var adopted = await AdoptServiceAsync(h, d, service.Sid);
        Assert.Equal("Done", adopted.GetProperty("status").GetString());
        Assert.False(list.IsCompleted);
        release.Set();
        var listed = await list;
        Assert.Single(listed.GetProperty("services").EnumerateArray());
        // The adoption read the service, its campaign and its numbers itself, under the lock (not from the list).
        Assert.True(h.Fake.Requests.Count(r => r.Uri.AbsolutePath == $"/v1/Services/{service.Sid}/PhoneNumbers") >= 2);
        Assert.True(h.Fake.Requests.Count(r => r.Uri.AbsolutePath == $"/v1/Services/{service.Sid}/Compliance/Usa2p") >= 2);
        Assert.Contains(h.Fake.Requests, r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == $"/v1/Services/{service.Sid}");
    }

    [Fact]
    public async Task Adopt_refuses_unapproved_campaign()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (inReview, _, _) = ReadyService(h, d, campaignStatus: "IN_PROGRESS");
        Assert.Equal("campaign-not-approved", ReasonCode(await AdoptServiceAsync(h, d, inReview.Sid, expected: HttpStatusCode.Conflict)));
        var noCampaign = h.Twilio.AddService(d.AccountSid, "No campaign");
        h.Twilio.AddNumber(d.AccountSid, Phone(), noCampaign.Sid);
        Assert.Equal("campaign-not-approved", ReasonCode(await AdoptServiceAsync(h, d, noCampaign.Sid, expected: HttpStatusCode.Conflict)));
        // A service the account does not have.
        Assert.Equal("service-not-found", ReasonCode(await AdoptServiceAsync(h, d, "MGtest99999999999999999999999999", expected: HttpStatusCode.Conflict)));

        Assert.Empty(Writes(h));
        Assert.Null(await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService));
        Assert.Null(TwilioProvisioning.ConfigValue(await ConnectionAsync(d), "messagingServiceSid"));
    }

    [Fact]
    public async Task Adopt_refuses_service_without_numbers()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (empty, _, _) = ReadyService(h, d, numbers: 0);
        Assert.Equal("no-numbers", ReasonCode(await AdoptServiceAsync(h, d, empty.Sid, expected: HttpStatusCode.Conflict)));

        // A service that routes inbound texts by each number's own webhook would ignore ours: the dealer turns that off, we do not.
        var (onNumber, _, _) = ReadyService(h, d);
        onNumber.Fields["use_inbound_webhook_on_number"] = "true";
        Assert.Equal("inbound-webhook-on-number", ReasonCode(await AdoptServiceAsync(h, d, onNumber.Sid, expected: HttpStatusCode.Conflict)));
        Assert.Empty(Writes(h));
        Assert.Equal("true", onNumber.Fields["use_inbound_webhook_on_number"]);
    }

    [Fact]
    public async Task Adopt_warns_before_replacing_foreign_webhooks()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, _) = ReadyService(h, d, inbound: ForeignInbound, status: ForeignStatus);

        var warned = await AdoptServiceAsync(h, d, service.Sid, expected: HttpStatusCode.Conflict);
        Assert.Equal("webhooks-would-be-replaced", ReasonCode(warned));
        var detail = warned.GetProperty("detail").GetString()!;
        Assert.Contains("crm.other-vendor.example", detail, StringComparison.Ordinal);
        Assert.Contains("status.other-vendor.example", detail, StringComparison.Ordinal);
        // Host names only: never the URLs (their tokens) in the problem or a log.
        Assert.All(_seen, s => Assert.DoesNotContain("fake-hook-token", s, StringComparison.Ordinal));
        Assert.All(_seen, s => Assert.DoesNotContain("/twilio/in", s, StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("fake-hook-token", StringComparison.Ordinal));
        Assert.Empty(Writes(h));
        Assert.Equal((ForeignInbound, ForeignStatus), (service.Fields["inbound_request_url"], service.Fields["status_callback"]));

        var adopted = await AdoptServiceAsync(h, d, service.Sid, replaceWebhooks: true);
        Assert.Equal("Done", adopted.GetProperty("status").GetString());
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/", service.Fields["inbound_request_url"], StringComparison.Ordinal);
        Assert.EndsWith("/sms" + TwilioSmsProvider.ConnectionOverrides, service.Fields["inbound_request_url"], StringComparison.Ordinal);
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/", service.Fields["status_callback"], StringComparison.Ordinal);
        Assert.EndsWith("/status" + TwilioSmsProvider.ConnectionOverrides, service.Fields["status_callback"], StringComparison.Ordinal);

    }

    [Fact]
    public async Task Adopt_marks_brand_steps_done_and_creates_nothing()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        // Final review B4: a URL on our own host that is not this connection's route key may be another DealerDynamo connection's, so it is
        // replaced only with replaceWebhooks (Adopt_warns_before_taking_over_another_connections_webhooks covers the refusal).
        var (service, campaign, _) = ReadyService(h, d, inbound: ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/fake-old-key/sms");
        var before = (h.Twilio.Services.Count, h.Twilio.Campaigns.Count, h.Twilio.Brands.Count, h.Twilio.Numbers.Count, h.Twilio.Accounts.Count,
            h.Twilio.CustomerProfiles.Count, h.Twilio.TrustProducts.Count);

        var adopted = await AdoptServiceAsync(h, d, service.Sid, replaceWebhooks: true);
        Assert.Equal((OnboardingSteps.MessagingService, service.Sid), (adopted.GetProperty("step").GetString(), adopted.GetProperty("providerRef").GetString()));

        foreach (var step in new[] { OnboardingSteps.BusinessProfile, OnboardingSteps.Brand, OnboardingSteps.Campaign, OnboardingSteps.MessagingService })
        {
            var row = (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, step))!;
            Assert.Equal((OnboardingStepStatus.Done, (string?)null), (row.Status, row.LastError));
            Assert.True(OnboardingService.IsAdopted(row.ConfigJson), step);
        }
        Assert.Equal(campaign.Sid, (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!.ProviderRef);
        Assert.Equal(campaign.Fields["BrandRegistrationSid"], (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand))!.ProviderRef);
        // The carrier opt-out confirmation stays the operator's.
        Assert.Null(await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.CarrierOptOut));
        // The overview says the steps were adopted.
        var overview = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding");
        var brandSteps = overview.GetProperty("tracks").EnumerateArray().Single(t => t.GetProperty("track").GetString() == "SmsBrand")
            .GetProperty("units")[0].GetProperty("steps").EnumerateArray().ToList();
        Assert.All(brandSteps.Take(4), s => Assert.True(s.GetProperty("adopted").GetBoolean()));
        Assert.False(brandSteps[4].GetProperty("adopted").GetBoolean());

        // The ids adopted are recorded on the connection (nothing secret).
        var connection = await ConnectionAsync(d);
        Assert.Equal(service.Sid, TwilioProvisioning.ConfigValue(connection, "messagingServiceSid"));
        Assert.Equal(campaign.Sid, TwilioProvisioning.ConfigValue(connection, "campaignSid"));
        Assert.DoesNotContain(d.Token, connection.ConfigJson, StringComparison.Ordinal);

        // Nothing was created in the dealer's account: the only write is the service's two URLs.
        Assert.Equal(before, (h.Twilio.Services.Count, h.Twilio.Campaigns.Count, h.Twilio.Brands.Count, h.Twilio.Numbers.Count, h.Twilio.Accounts.Count,
            h.Twilio.CustomerProfiles.Count, h.Twilio.TrustProducts.Count));
        var write = Assert.Single(Writes(h));
        Assert.Equal((HttpMethod.Post, $"/v1/Services/{service.Sid}"), (write.Method, write.Uri.AbsolutePath));
        Assert.Equal(["InboundRequestUrl", "StatusCallback"], write.Form.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(Basic(d.AccountSid, d.Token), write.Authorization);
        Assert.DoesNotContain(h.Fake.Requests, r => r.Uri.AbsolutePath.Contains("BrandRegistrations", StringComparison.Ordinal)
            || (r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/Compliance/Usa2p", StringComparison.Ordinal))
            || (r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/Services")
            || r.Uri.AbsolutePath.Contains("IncomingPhoneNumbers", StringComparison.Ordinal)
            || r.Uri.Host == "trusthub.twilio.com"
            || r.Authorization == Basic(FakeTwilioProvisioning.ParentSid, FakeTwilioProvisioning.ParentToken));

        // The URLs carry the connection's now-active route key (promoted once Twilio confirmed).
        var key = await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(d.TenantId, d.ConnectionId, default);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.InboundPath(key!) + TwilioSmsProvider.ConnectionOverrides, service.Fields["inbound_request_url"]);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.StatusPath(key!) + TwilioSmsProvider.ConnectionOverrides, service.Fields["status_callback"]);
    }

    [Fact]
    public async Task Adopt_number_creates_sender_and_send_goes_through_dealer_account()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h, apiKey: true);
        var (service, number) = await AdoptedAsync(h, d);
        var phone = number.Fields["phone_number"];

        // The adoption calls used the dealer's API key pair (as the managed path prefers a key pair).
        Assert.All(h.Fake.Requests, r => Assert.Equal(Basic(d.KeySid!, d.KeySecret!), r.Authorization));
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            var sender = await db.Set<ProviderSender>().AsNoTracking().SingleAsync(s => s.RooftopId == d.RooftopA);
            Assert.Equal((d.ConnectionId, phone, ProviderSenderStatus.Active, true), (sender.ConnectionId, sender.Address, sender.Status, sender.IsDefault));
        }
        var numberStep = (await StepAsync(d.TenantId, OnboardingTrack.SmsRooftop, d.RooftopA, OnboardingSteps.Number))!;
        Assert.Equal((OnboardingStepStatus.Done, number.Sid), (numberStep.Status, numberStep.ProviderRef));
        Assert.Equal(1L, Convert.ToInt64(await AdminScalarAsync(d.TenantId,
            "SELECT COUNT(*) FROM integration.InboundAddress WHERE TenantId = @t AND RooftopId = @r AND Address = @a", ("@t", d.TenantId), ("@r", d.RooftopA), ("@a", phone))));

        // The test text goes out on the dealer's account, from the adopted number, through the adopted service.
        var to = Phone();
        await ConsentedCustomerAsync(d.TenantId, to);
        var (messageId, send) = await TestSendAsync(h, d, to);
        Assert.Equal($"/2010-04-01/Accounts/{d.AccountSid}/Messages.json", send.Uri.AbsolutePath);
        Assert.Equal(Basic(d.KeySid!, d.KeySecret!), send.Authorization);
        Assert.Equal((service.Sid, phone, to), (send.Form["MessagingServiceSid"], send.Form["From"], send.Form["To"]));

        // Delivered: the step completes; the operator marks the rooftop live.
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == messageId)).DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, d.TenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(d.TenantId, OnboardingTrack.SmsRooftop, d.RooftopA, OnboardingSteps.TestSend))!.Status);
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/onboarding/sms-rooftop/live", new { rooftopId = d.RooftopA, status = "Done", reason = "Test text delivered" });
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));

        // A staff text, through the normal path, on the dealer's account.
        var customer = await ConsentedCustomerAsync(d.TenantId, Phone());
        Guid staffId;
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            var customerPhone = await db.Set<CustomerPhone>().Where(p => p.CustomerId == customer).Select(p => p.Number).SingleAsync();
            var queued = await h.Services.GetRequiredService<MessageService>().QueueAsync(db,
                new SendMessageInput(customer, d.RooftopA, ContactChannel.Sms, customerPhone, null, "Your car is ready, see you soon.", null),
                MessagePurpose.Conversational, new HashSet<Guid> { d.RooftopA }, default);
            staffId = queued.MessageId!.Value;
        }
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, staffId, default));
        var staff = h.Fake.Requests.Last(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/Messages.json", StringComparison.Ordinal));
        Assert.Equal($"/2010-04-01/Accounts/{d.AccountSid}/Messages.json", staff.Uri.AbsolutePath);
        Assert.Equal("Your car is ready, see you soon.", staff.Form["Body"]);
        Assert.Equal(Basic(d.KeySid!, d.KeySecret!), staff.Authorization);
        // Never the parent account, and no phone number in a log.
        Assert.DoesNotContain(h.Fake.Requests, r => r.Authorization == Basic(FakeTwilioProvisioning.ParentSid, FakeTwilioProvisioning.ParentToken));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(phone, StringComparison.Ordinal) || e.AllText.Contains(to, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Inbound_and_status_callbacks_verify_with_the_dealer_token()
    {
        var h = await HostAsync();
        // With a key pair stored too: Twilio signs callbacks with the account's auth token, never the key.
        var d = await DealerAsync(h, apiKey: true);
        var (service, number) = await AdoptedAsync(h, d);
        var to = Phone();
        var customer = await ConsentedCustomerAsync(d.TenantId, to);
        var (messageId, send) = await TestSendAsync(h, d, to);

        // The status callback (the URL the send carried), signed with the dealer's token.
        var callback = TwilioSmsProvider.WithoutFragment(send.Form["StatusCallback"])[ApiFactory.WebhooksPublicBaseUrl.Length..];
        var sid = await ReadAsync(d.TenantId, db => db.Set<Message>().Where(m => m.Id == messageId).Select(m => m.ProviderMessageId).SingleAsync());
        var status = new Dictionary<string, string>
        {
            ["AccountSid"] = d.AccountSid, ["MessageSid"] = sid!, ["MessageStatus"] = "delivered", ["From"] = send.Form["From"], ["To"] = to,
        };
        Assert.Equal(HttpStatusCode.NotFound, (await PostTwilioAsync(h, callback, d.KeySecret!, status)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostTwilioAsync(h, callback, "fake-not-the-dealer-token-0000", status)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostTwilioAsync(h, callback, d.Token, status)).StatusCode);
        Assert.Equal(DeliveryStatus.Delivered, await ReadAsync(d.TenantId, db => db.Set<Message>().Where(m => m.Id == messageId).Select(m => m.DeliveryStatus).SingleAsync()));

        // An inbound text to the adopted number, at the service's inbound URL, signed with the dealer's token.
        var inbound = TwilioSmsProvider.WithoutFragment(service.Fields["inbound_request_url"])[ApiFactory.WebhooksPublicBaseUrl.Length..];
        var inboundSid = "SMtest" + Guid.NewGuid().ToString("N")[..26];
        var text = new Dictionary<string, string>
        {
            ["AccountSid"] = d.AccountSid, ["MessageSid"] = inboundSid, ["From"] = to, ["To"] = number.Fields["phone_number"], ["Body"] = "Thanks, see you then", ["NumSegments"] = "1",
        };
        Assert.Equal(HttpStatusCode.NotFound, (await PostTwilioAsync(h, inbound, "fake-not-the-dealer-token-0000", text)).StatusCode);
        var accepted = await PostTwilioAsync(h, inbound, d.Token, text);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(ProviderWebhookEndpoints.EmptyTwiml, await accepted.Content.ReadAsStringAsync());
        var stored = await ReadAsync(d.TenantId, db => (from m in db.Set<Message>().AsNoTracking()
                                                         join c in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals c.Id
                                                         where m.ProviderMessageId == inboundSid
                                                         select new { m.Direction, c.RooftopId, c.CustomerId }).SingleAsync());
        Assert.Equal((Direction.Inbound, (Guid?)d.RooftopA, customer), (stored.Direction, stored.RooftopId, stored.CustomerId));
    }

    [Fact]
    public async Task Number_of_another_rooftop_is_refused()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, numbers) = ReadyService(h, d, numbers: 2);

        // Before the service is adopted there is nothing to take numbers from.
        Assert.Equal("out-of-order", (await ActAsync(h, d.TenantId, "adopt-number", new { rooftopId = d.RooftopA, phoneNumberSid = numbers[0].Sid },
            HttpStatusCode.Conflict)).GetProperty("reasonCode").GetString());
        await AdoptServiceAsync(h, d, service.Sid);
        await AdoptNumberAsync(h, d, d.RooftopA, numbers[0].Sid);

        Assert.Equal("number-assigned-to-another-rooftop", ReasonCode(await AdoptNumberAsync(h, d, d.RooftopB, numbers[0].Sid, HttpStatusCode.Conflict)));
        // A number of the account that is not in the adopted service.
        var outside = h.Twilio.AddNumber(d.AccountSid, Phone());
        Assert.Equal("number-not-in-service", ReasonCode(await AdoptNumberAsync(h, d, d.RooftopB, outside.Sid, HttpStatusCode.Conflict)));
        // The other rooftop takes the service's other number.
        await AdoptNumberAsync(h, d, d.RooftopB, numbers[1].Sid);

        await using var db = TenantScope.Create(Sql, d.TenantId);
        var senders = await db.Set<ProviderSender>().AsNoTracking().ToListAsync();
        Assert.Equal(2, senders.Count);
        Assert.Equal(numbers[0].Fields["phone_number"], senders.Single(s => s.RooftopId == d.RooftopA).Address);
        Assert.Equal(numbers[1].Fields["phone_number"], senders.Single(s => s.RooftopId == d.RooftopB).Address);
        Assert.DoesNotContain(Writes(h), w => w.Uri.AbsolutePath.Contains("PhoneNumbers", StringComparison.Ordinal));
    }

    /// <summary>
    /// Staff console Task 14: the list says which of this dealer's stores already sends from each number (<c>assignedRooftopId</c>), and
    /// never names another dealer's store, even for the same phone number.
    /// </summary>
    [Fact]
    public async Task List_says_which_store_uses_each_number_and_only_for_this_dealer()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, numbers) = ReadyService(h, d, numbers: 2);

        // Another dealer sends from a phone number that this dealer's service also lists.
        var other = await DealerAsync(h);
        var (otherService, _, otherNumbers) = ReadyService(h, other, numbers: 1);
        await AdoptServiceAsync(h, other, otherService.Sid);
        await AdoptNumberAsync(h, other, other.RooftopA, otherNumbers[0].Sid);
        var shared = h.Twilio.AddNumber(d.AccountSid, otherNumbers[0].Fields["phone_number"], service.Sid);

        await AdoptServiceAsync(h, d, service.Sid);
        await AdoptNumberAsync(h, d, d.RooftopB, numbers[1].Sid);

        var list = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/onboarding/sms/adoption");
        var listed = list.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("sid").GetString() == service.Sid)
            .GetProperty("numbers").EnumerateArray().ToDictionary(n => n.GetProperty("sid").GetString()!, n => n.GetProperty("assignedRooftopId"));
        Assert.Equal(d.RooftopB, listed[numbers[1].Sid].GetGuid());
        Assert.Equal(JsonValueKind.Null, listed[numbers[0].Sid].ValueKind);
        Assert.Equal(JsonValueKind.Null, listed[shared.Sid].ValueKind);
        Assert.DoesNotContain(other.RooftopA.ToString(), _seen.Last(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Adopt_twice_is_idempotent()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, numbers) = ReadyService(h, d);
        await AdoptServiceAsync(h, d, service.Sid);
        var number = await AdoptNumberAsync(h, d, d.RooftopA, numbers[0].Sid);

        async Task<string> StateAsync() => string.Join("\n", (await AdminQueryAsync(d.TenantId,
                "SELECT CONVERT(nvarchar(max), CONVERT(varbinary(8), RowVersion), 1) FROM integration.MessagingOnboarding WHERE TenantId = @t " +
                "UNION ALL SELECT CONVERT(nvarchar(max), CONVERT(varbinary(8), RowVersion), 1) FROM integration.ProviderConnection WHERE TenantId = @t " +
                "UNION ALL SELECT CAST(COUNT(*) AS nvarchar(20)) FROM integration.ProviderWebhookRoute WHERE TenantId = @t " +
                "UNION ALL SELECT CAST(COUNT(*) AS nvarchar(20)) FROM integration.ProviderSender WHERE TenantId = @t", ("@t", d.TenantId)))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal));
        var state = await StateAsync();
        var writes = Writes(h).Count;
        var urls = (service.Fields["inbound_request_url"], service.Fields["status_callback"]);

        Assert.Equal(service.Sid, (await AdoptServiceAsync(h, d, service.Sid)).GetProperty("providerRef").GetString());
        var again = await AdoptNumberAsync(h, d, d.RooftopA, numbers[0].Sid);
        Assert.Equal(number.GetProperty("senderId").GetGuid(), again.GetProperty("senderId").GetGuid());
        Assert.Equal(state, await StateAsync());
        Assert.Equal(writes, Writes(h).Count);
        Assert.Equal(urls, (service.Fields["inbound_request_url"], service.Fields["status_callback"]));

        // Switching to another service after adoption is not supported.
        var (other, _, _) = ReadyService(h, d);
        Assert.Equal("service-already-adopted", ReasonCode(await AdoptServiceAsync(h, d, other.Sid, expected: HttpStatusCode.Conflict)));
        Assert.Equal(state, await StateAsync());
        Assert.Equal(writes, Writes(h).Count);
    }

    [Theory]
    [InlineData("business-profile")]
    [InlineData("brand")]
    [InlineData("campaign")]
    [InlineData("messaging-service")]
    [InlineData("number")]
    public async Task Managed_steps_refused_in_dealer_owned_mode(string action)
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        object body = action switch
        {
            "campaign" => new { useCase = "MIXED", sampleMessages = new[] { "Fake Motors: your car is ready. Reply STOP to opt out.", "Fake Motors: thanks for asking. Reply STOP to opt out." } },
            "number" => new { rooftopId = d.RooftopA },
            _ => new { },
        };
        var refused = await ActAsync(h, d.TenantId, action, body, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(TwilioProvisioning.AccountModeDealerOwned, ReasonCode(refused));
        Assert.Empty(h.Fake.Requests);
        await using var db = TenantScope.Create(Sql, d.TenantId);
        Assert.Empty(await db.Set<MessagingOnboarding>().ToListAsync());
    }

    /// <summary>Ends the tenant's <c>sms.dealerOwnedAccount</c> period now (as an operator would when the contract term ends).</summary>
    private async Task EndDealerOwnedEntitlementAsync(Guid tenantId)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        var row = (await entitlements.ListAsync(ops, default)).Single(e => e.Key == EntitlementKeys.SmsDealerOwnedAccount);
        Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, row.Id, DateTime.UtcNow.AddMinutes(-1), "term ended", default));
    }

    [Fact]
    public async Task Entitlement_ending_keeps_a_dealer_owned_channel_dealer_owned()
    {
        // Final review B2 (ruling R14: the connection decides): the dealer-owned connection exists, so the entitlement's period ending does not
        // turn the channel managed: adoption still works (not not-dealer-owned) and the managed subaccount step is refused before any provider
        // call, so no orphan platform subaccount is created.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await EndDealerOwnedEntitlementAsync(d.TenantId);
        var accounts = h.Twilio.Accounts.Count;

        var refused = await ActAsync(h, d.TenantId, "subaccount", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(TwilioProvisioning.AccountModeDealerOwned, ReasonCode(refused));
        Assert.Empty(h.Fake.Requests);
        Assert.Equal(accounts, h.Twilio.Accounts.Count);

        var (service, _, numbers) = ReadyService(h, d);
        await AdoptServiceAsync(h, d, service.Sid);
        Assert.Equal(service.Sid, (await AdoptServiceAsync(h, d, service.Sid)).GetProperty("providerRef").GetString());
        await AdoptNumberAsync(h, d, d.RooftopA, numbers[0].Sid);
    }

    [Fact]
    public async Task Reconciler_flags_changed_webhooks_and_takes_channel_out_of_live()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _) = await AdoptedAsync(h, d);
        var campaign = h.Twilio.Campaigns.Values.Single(c => c.Fields["service"] == service.Sid);
        // The rooftop's test text delivered and the rooftop live (set directly: this test is about drift).
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            foreach (var step in new[] { OnboardingSteps.TestSend, OnboardingSteps.Live })
                db.Add(new MessagingOnboarding
                {
                    TenantId = d.TenantId, Track = OnboardingTrack.SmsRooftop, RooftopId = d.RooftopA, Step = step, Status = OnboardingStepStatus.Done, UpdatedByName = "test",
                });
            await db.SaveChangesAsync();
        }
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        // Adoption keeps the reconciler scheduled: the adopted service is re-checked.
        Assert.NotNull(await ReconcileDueAsync(d.TenantId));

        // No drift: nothing changes, and the checks only read.
        var writes = Writes(h).Count;
        await ReconcileAsync(h, d.TenantId);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(writes, Writes(h).Count);
        Assert.NotNull(await ReconcileDueAsync(d.TenantId));

        // The campaign loses its approval: recorded on the campaign step; the channel stays live (only the first two drifts take it down).
        campaign.Status = "FAILED";
        await ReconcileAsync(h, d.TenantId);
        var campaignStep = (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal((OnboardingStepStatus.Done, "campaign-not-approved"), (campaignStep.Status, campaignStep.LastError));
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        campaign.Status = "VERIFIED";
        await ReconcileAsync(h, d.TenantId);
        Assert.Null((await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!.LastError);

        // Someone points the service's inbound URL elsewhere: the step is ActionRequired and the channel is no longer live.
        var ours = service.Fields["inbound_request_url"];
        service.Fields["inbound_request_url"] = ForeignInbound;
        await ReconcileAsync(h, d.TenantId);
        var serviceStep = (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, "webhooks-changed"), (serviceStep.Status, serviceStep.LastError));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(writes, Writes(h).Count);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("fake-hook-token", StringComparison.Ordinal));

        // The operator adopts the same service again (with consent to replace): our URLs are back, the step Done, the channel live.
        var repaired = await AdoptServiceAsync(h, d, service.Sid, replaceWebhooks: true);
        Assert.Equal(("Done", JsonValueKind.Null), (repaired.GetProperty("status").GetString(), repaired.GetProperty("lastError").ValueKind));
        serviceStep = (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (serviceStep.Status, serviceStep.LastError));
        var key = await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(d.TenantId, d.ConnectionId, default);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.InboundPath(key!) + TwilioSmsProvider.ConnectionOverrides, service.Fields["inbound_request_url"]);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.StatusPath(key!) + TwilioSmsProvider.ConnectionOverrides, service.Fields["status_callback"]);
        Assert.NotEqual(ours, service.Fields["inbound_request_url"]);
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl, service.Fields["inbound_request_url"], StringComparison.Ordinal);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        await ReconcileAsync(h, d.TenantId);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));

        // The service is deleted in the dealer's account.
        h.Twilio.Services.TryRemove(service.Sid, out _);
        await ReconcileAsync(h, d.TenantId);
        serviceStep = (await StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, "adopted-service-missing"), (serviceStep.Status, serviceStep.LastError));
        Assert.False(await LiveAsync(d.TenantId, d.RooftopA));
    }

    // ---- final review B3/B4: adoption guards ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Adopt_refuses_a_mode_switch_over_managed_era_progress()
    {
        // Final review B3 (ruling R15): the unit's messaging service was set up in managed mode (Done, no adopted marker). Adopting is refused
        // before any provider call; nothing is written anywhere.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var (service, _, _) = ReadyService(h, d);
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            db.Add(new MessagingOnboarding
            {
                TenantId = d.TenantId, Track = OnboardingTrack.SmsBrand, RooftopId = null, Step = OnboardingSteps.MessagingService,
                Status = OnboardingStepStatus.Done, ProviderRef = "MGtest000000000000000000000000b3", UpdatedByName = "managed-era",
            });
            await db.SaveChangesAsync();
        }
        var inbound = service.Fields.GetValueOrDefault("inbound_request_url");

        var refused = await AdoptServiceAsync(h, d, service.Sid, replaceWebhooks: true, expected: HttpStatusCode.Conflict);
        Assert.Equal(TwilioAdoption.ModeSwitchNotSupported, ReasonCode(refused));
        Assert.Empty(h.Fake.Requests);
        Assert.Equal(inbound, service.Fields.GetValueOrDefault("inbound_request_url"));
        Assert.Null(TwilioProvisioning.ConfigValue(await ConnectionAsync(d), "messagingServiceSid"));
        Assert.False(OnboardingService.IsAdopted((await ServiceStepAsync(d))!.ConfigJson));

        // A fresh dealer-owned tenant (no managed-era rows) adopts as before.
        var fresh = await DealerAsync(h);
        var (freshService, _, _) = ReadyService(h, fresh);
        Assert.Equal("Done", (await AdoptServiceAsync(h, fresh, freshService.Sid)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Adopt_warns_before_taking_over_another_connections_webhooks()
    {
        // Final review B4: the service already points at our host, but with another DealerDynamo connection's route key (another tenant or brand
        // unit holding keys to this account). Adoption needs consent, and the problem names the host only: never the other route key.
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var otherKey = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var otherInbound = ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.InboundPath(otherKey) + TwilioSmsProvider.ConnectionOverrides;
        var otherStatus = ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.StatusPath(otherKey) + TwilioSmsProvider.ConnectionOverrides;
        var (service, _, _) = ReadyService(h, d, inbound: otherInbound, status: otherStatus);

        var refused = await AdoptServiceAsync(h, d, service.Sid, expected: HttpStatusCode.Conflict);
        Assert.Equal(TwilioAdoption.WebhooksWouldBeReplaced, ReasonCode(refused));
        Assert.Contains("hooks.dealer.example", refused.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        Assert.DoesNotContain(otherKey, _seen.Last(), StringComparison.Ordinal);
        Assert.Empty(Writes(h));
        Assert.Equal(otherInbound, service.Fields["inbound_request_url"]);

        // With consent: our own route key replaces it.
        await AdoptServiceAsync(h, d, service.Sid, replaceWebhooks: true);
        var key = await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(d.TenantId, d.ConnectionId, default);
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.InboundPath(key!) + TwilioSmsProvider.ConnectionOverrides, service.Fields["inbound_request_url"]);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(otherKey, StringComparison.Ordinal));

        // Our own URLs (this connection's key) never ask: adopting again is the idempotent repeat.
        var writes = Writes(h).Count;
        await AdoptServiceAsync(h, d, service.Sid);
        Assert.Equal(writes, Writes(h).Count);
    }

    // ---- final review B1/B5: refused keys on the adopted service's check ---------------------------------------------------------------------

    /// <summary>Adopted and live at rooftop A (test send and live set directly).</summary>
    private async Task<FakeTwilioProvisioning.Obj> LiveAdoptedAsync(Host h, Dealer d)
    {
        var (service, _) = await AdoptedAsync(h, d);
        await using (var db = TenantScope.Create(Sql, d.TenantId))
        {
            foreach (var step in new[] { OnboardingSteps.TestSend, OnboardingSteps.Live })
                db.Add(new MessagingOnboarding
                {
                    TenantId = d.TenantId, Track = OnboardingTrack.SmsRooftop, RooftopId = d.RooftopA, Step = step, Status = OnboardingStepStatus.Done, UpdatedByName = "test",
                });
            await db.SaveChangesAsync();
        }
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        return service;
    }

    /// <summary>Staff store new keys through the ops endpoint (verified with the fake, If-Match from the list).</summary>
    private async Task PutKeysAsync(Host h, Dealer d, object credentials)
    {
        var list = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{d.TenantId}/connections");
        var view = list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == d.ConnectionId);
        await RawAsync(h, HttpMethod.Put, $"/ops/tenants/{d.TenantId}/connections/{d.ConnectionId}/secret", new { credentials }, HttpStatusCode.NoContent,
            ifMatch: "\"" + view.GetProperty("rowVersion").GetString() + "\"");
    }

    private Task<MessagingOnboarding?> ServiceStepAsync(Dealer d) => StepAsync(d.TenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService);

    [Fact]
    public async Task Reconciler_401_recovers_after_a_key_put()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        await LiveAdoptedAsync(h, d);
        var writes = Writes(h).Count;

        // The dealer rotates the auth token at Twilio: the check is refused (401). The connection is AuthFailed (sends stop); the step stays Done
        // with the code, so the adoption is not lost.
        d.Account.Fields["auth_token"] = "fake-dealer-rotated-token-b1b1";
        await ReconcileAsync(h, d.TenantId);
        var step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, TwilioProvisioning.AuthFailedCode), (step.Status, step.LastError));
        Assert.Equal((ProviderConnectionStatus.AuthFailed, TwilioProvisioning.AuthFailedCode), ((await ConnectionAsync(d)).Status, (await ConnectionAsync(d)).LastError));
        Assert.NotNull(await ReconcileDueAsync(d.TenantId));

        // Staff store the new token: the connection is Active again, and the next check clears the step's error. Texting is back without
        // re-adopting anything.
        await PutKeysAsync(h, d, new { twilioAuthToken = "fake-dealer-rotated-token-b1b1" });
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        await ReconcileAsync(h, d.TenantId);
        step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
        Assert.Equal(writes, Writes(h).Count);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("fake-dealer-rotated-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconciler_403_records_twilio_forbidden_and_clears_on_the_next_clean_check()
    {
        var h = await HostAsync();
        var d = await DealerAsync(h);
        var service = await LiveAdoptedAsync(h, d);

        h.Twilio.Intercept = seen => seen.Uri.Host == "messaging.twilio.com" && seen.Uri.AbsolutePath == $"/v1/Services/{service.Sid}"
            ? FakeTwilio.Json(HttpStatusCode.Forbidden, FakeTwilio.Error(20403, 403))
            : null;
        await ReconcileAsync(h, d.TenantId);
        var step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, TwilioAdoption.ForbiddenCode), (step.Status, step.LastError));
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));

        h.Twilio.Intercept = null;
        await ReconcileAsync(h, d.TenantId);
        step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
    }

    [Fact]
    public async Task Reconciler_notices_a_rotated_token_when_sends_use_an_api_key()
    {
        // Final review B5: sends and the service read use the key pair and keep working; Twilio signs inbound texts and status callbacks with the
        // auth token, so the reconciler checks the token too.
        var h = await HostAsync();
        var d = await DealerAsync(h, apiKey: true);
        await LiveAdoptedAsync(h, d);

        d.Account.Fields["auth_token"] = "fake-dealer-rotated-token-b5b5";
        await ReconcileAsync(h, d.TenantId);
        var tokenCheck = h.Fake.Requests.Last(r => r.Uri.AbsolutePath == $"/2010-04-01/Accounts/{d.AccountSid}.json");
        Assert.Equal(Basic(d.AccountSid, d.Token), tokenCheck.Authorization);
        var step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, TwilioProvisioning.AuthFailedCode), (step.Status, step.LastError));
        Assert.Equal(ProviderConnectionStatus.AuthFailed, (await ConnectionAsync(d)).Status);

        await PutKeysAsync(h, d, new { twilioAuthToken = "fake-dealer-rotated-token-b5b5", twilioApiKeySid = d.KeySid, twilioApiKeySecret = d.KeySecret });
        await ReconcileAsync(h, d.TenantId);
        step = (await ServiceStepAsync(d))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        Assert.Equal(ProviderConnectionStatus.Active, (await ConnectionAsync(d)).Status);
        Assert.True(await LiveAsync(d.TenantId, d.RooftopA));
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<DealerPlatform.Data.PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private async Task<object?> AdminScalarAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.ScalarAsync(admin, sql, args);
    }

    private async Task<List<object?[]>> AdminQueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private async Task<DateTime?> ReconcileDueAsync(Guid tenantId) => (DateTime?)await AdminScalarAsync(tenantId,
        "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @t AND CompletedAt IS NULL",
        ("@t", (object)tenantId), ("@k", CrmEvents.OnboardingReconcileJob));
}
