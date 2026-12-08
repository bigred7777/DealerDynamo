using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Onboarding;

/// <summary>
/// Plan 4 Task 12 (spec 7.7): Twilio onboarding provisioning through the ops actions, against the stateful <see cref="FakeTwilioProvisioning"/>
/// (no live calls): subaccount and connection, Trust Hub profile, brand, campaign, messaging service, numbers, the test send and the reconciler;
/// idempotent creates (look up before create, unknown outcomes never retried blind); and the carried requirements (secret orphan, impersonation,
/// reason codes only, revert refusals). Every credential, SID and EIN here is obviously fake.
/// </summary>
[Collection("platform")]
public sealed class TwilioProvisioningTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ProvisioningFailed = "https://dealer-platform/errors/provisioning-failed";
    private const string OutOfOrder = "https://dealer-platform/errors/onboarding-out-of-order";
    private const string BrandSubmitted = "https://dealer-platform/errors/onboarding-brand-submitted";

    // Distinctive fake PII (the repo is public; "00-" EINs are never issued): searched for in bodies, logs, audit rows and step errors.
    private const string Ein = "00-0071234";
    private const string EinDigits = "000071234";
    private const string LegalName = "Fakeprov Motors Group LLC";
    private const string Street = "77 Nowhereprov Lane";
    private const string City = "Fakeburgton";
    private const string FirstName = "Provisiona";
    private const string LastName = "Fakewhistle";
    private const string ContactEmail = "prov.contact.8812@example.test";
    private const string ContactPhone = "(555) 010-8812";

    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];
    private readonly List<string> _seen = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync()
    {
        // Midday in the rooftops' zone, so quiet hours never defer the test text.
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

    /// <summary>The API with Twilio answered by a fresh fake (and, unless <paramref name="parent"/> is false, the parent account configured).</summary>
    private async Task<Host> HostAsync(bool parent = true)
    {
        var twilio = new FakeTwilioProvisioning();
        var fake = new FakeTwilio { Provisioning = twilio };
        var app = _api.WithWebHostBuilder(b =>
        {
            if (parent)
            {
                b.UseSetting(MessagingProviders.TwilioParentAccountSidKey, FakeTwilioProvisioning.ParentSid);
                b.UseSetting(MessagingProviders.TwilioParentAuthTokenKey, FakeTwilioProvisioning.ParentToken);
            }
            // The real Twilio adapter sends (the test environment otherwise forces the logging providers).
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

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync() => await CrmTestData.TenantAsync(Sql, "Prov");

    private async Task<JsonElement> SendAsync(Host h, HttpMethod method, string path, object? body, HttpStatusCode expected, string? problemType = null,
        string? ifMatch = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        var response = await h.Op.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {text}");
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}"
            + (response.StatusCode == HttpStatusCode.InternalServerError ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)])) : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return json;
    }

    private Task<JsonElement> ActAsync(Host h, Guid tenantId, string action, object body, HttpStatusCode expected = HttpStatusCode.OK, string? problemType = null,
        string? ifMatch = null) =>
        SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms/{action}", body, expected, problemType, ifMatch);

    private static object Profile(Guid? rooftopId = null) => new
    {
        rooftopId,
        legalName = LegalName,
        ein = Ein,
        address = new { street = Street, city = City, state = "OH", postalCode = "43002" },
        contact = new { firstName = FirstName, lastName = LastName, email = ContactEmail, phone = ContactPhone },
        website = "https://fakeprov.example.test",
    };

    private static string[] Samples(string brand = LegalName) =>
    [
        $"{brand}: your vehicle is ready for pickup. Reply STOP to opt out.",
        $"{brand}: thanks for your inquiry about the 2024 model. Reply STOP to opt out.",
    ];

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

    private async Task<MessagingOnboarding?> StepAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
    }

    private async Task<List<ProviderConnection>> ConnectionsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().OrderBy(c => c.CreatedAt).ToListAsync();
    }

    private async Task GrantAsync(Guid tenantId, Guid? rooftopId, string key, string value)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.GrantAsync(ops, tenantId, rooftopId, key, value, CrmTestData.EntitledSince, null,
            "TEST-CONTRACT", "test", default));
    }

    /// <summary>Runs the reconciler for the tenant as the scheduler would: in one transaction on a dp_app context.</summary>
    private async Task ReconcileAsync(Host h, Guid tenantId, int batchSize = OnboardingReconcilerJobHandler.DefaultBatchSize)
    {
        var sp = h.Services;
        var handler = new OnboardingReconcilerJobHandler(sp.GetRequiredService<TwilioProvisioningClient>(), sp.GetRequiredService<ConnectionSecretReader>(),
            sp.GetRequiredService<OnboardingService>(), sp.GetRequiredService<ProviderConnectionService>(), _api.Time,
            sp.GetRequiredService<ILogger<OnboardingReconcilerJobHandler>>(), batchSize, routes: sp.GetRequiredService<ProviderWebhookRouteService>());
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.OnboardingReconcileJob, tenantId, 1, Guid.NewGuid()), db, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<DateTime?> ReconcileDueAsync(Guid tenantId) => (DateTime?)await AdminScalarAsync(tenantId,
        "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @t AND CompletedAt IS NULL",
        ("@t", tenantId), ("@k", CrmEvents.OnboardingReconcileJob));

    private static string SubaccountSid(ProviderConnection connection) => TwilioProvisioning.ConfigValue(connection, "subaccountSid")!;

    /// <summary>Drives the group's brand unit (or a rooftop unit) from nothing to messaging-service Done, approving at the fake as Twilio would.</summary>
    private async Task BrandUnitLiveAsync(Host h, Guid tenantId, Guid? rooftopId = null)
    {
        if (rooftopId is { } r)
            await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(r), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId });
        var account = SubaccountSid((await ConnectionsAsync(tenantId)).Last(c => c.RooftopId == rooftopId));
        var profileBody = rooftopId is null ? Profile() : new { rooftopId };
        var profile = await ActAsync(h, tenantId, "business-profile", profileBody);
        Assert.Equal("WaitingOnProvider", profile.GetProperty("status").GetString());
        h.Twilio.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, rooftopId, OnboardingSteps.BusinessProfile))!.Status);
        // An approved profile is not resubmitted by accident (that would take the unit's SMS down); without a body the call is a no-op.
        var approved = await ActAsync(h, tenantId, "business-profile", Profile(rooftopId), HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("business-profile-approved", approved.GetProperty("reasonCode").GetString());
        Assert.Equal("Done", (await ActAsync(h, tenantId, "business-profile", new { rooftopId })).GetProperty("status").GetString());

        var brand = await ActAsync(h, tenantId, "brand", new { rooftopId });
        h.Twilio.Brands[brand.GetProperty("providerRef").GetString()!].Status = "APPROVED";
        await ReconcileAsync(h, tenantId);
        var campaign = await ActAsync(h, tenantId, "campaign", new { rooftopId, useCase = "MIXED", sampleMessages = Samples() });
        h.Twilio.Campaigns[campaign.GetProperty("providerRef").GetString()!].Status = "VERIFIED";
        await ReconcileAsync(h, tenantId);
        var service = await ActAsync(h, tenantId, "messaging-service", new { rooftopId });
        Assert.Equal("Done", service.GetProperty("status").GetString());
        Assert.All(h.Twilio.Services.Values.Where(s => s.Account == account), s => Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/",
            s.Fields["InboundRequestUrl"], StringComparison.Ordinal));
        // F2: Twilio's connection overrides (retry a 5xx and timeouts) on both service webhooks.
        Assert.All(h.Twilio.Services.Values.Where(s => s.Account == account), s =>
        {
            Assert.EndsWith("#rc=5&rp=5xx,ct,rt", s.Fields["InboundRequestUrl"], StringComparison.Ordinal);
            Assert.EndsWith("#rc=5&rp=5xx,ct,rt", s.Fields["StatusCallback"], StringComparison.Ordinal);
        });
    }

    private void AssertNoPii(string text)
    {
        foreach (var value in new[] { EinDigits, Ein, LegalName, Street, City, FirstName, LastName, ContactEmail, "5550108812", "fake reason", "fake text", "fake error" })
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the brief's tests -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Subaccount_creates_connection_and_stores_token_encrypted()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var created = await ActAsync(h, tenantId, "subaccount", new { });
        var connectionId = created.GetProperty("connectionId").GetGuid();

        var account = Assert.Single(h.Twilio.AccountsNamed(TwilioProvisioning.Name(tenantId, "sub")));
        var token = account.Fields["auth_token"];
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        Assert.Equal(connectionId, connection.Id);
        Assert.Equal((ProviderKind.Twilio, ProviderChannel.Sms, ProviderConnectionStatus.Active, (Guid?)null), (connection.Provider, connection.Channel, connection.Status, connection.RooftopId));
        Assert.Equal(account.Sid, SubaccountSid(connection));
        Assert.Equal(1, connection.SecretVersion);
        Assert.Equal(token[^4..], connection.SecretHint);
        // The subaccount was created with the parent's credentials.
        var post = Assert.Single(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/2010-04-01/Accounts.json");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(FakeTwilioProvisioning.ParentSid + ":" + FakeTwilioProvisioning.ParentToken)), post.Authorization);

        // Stored encrypted: the ciphertext holds no token bytes; the reader decrypts it.
        var blob = (byte[])(await AdminScalarAsync(tenantId,
            "SELECT Ciphertext FROM integration.ProviderConnectionSecret WHERE TenantId = @t AND ConnectionId = @c AND RetiredAt IS NULL", ("@t", tenantId), ("@c", connectionId)))!;
        Assert.Equal(-1, blob.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)));
        Assert.Equal(-1, blob.AsSpan().IndexOf(Encoding.Unicode.GetBytes(token)));
        var read = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, connectionId, 1, default);
        Assert.Equal(token, read.TwilioAuthToken);

        // Idempotent: a second call reuses the connection and creates nothing at Twilio.
        var again = await ActAsync(h, tenantId, "subaccount", new { });
        Assert.Equal(connectionId, again.GetProperty("connectionId").GetGuid());
        Assert.Single(h.Twilio.AccountsNamed(TwilioProvisioning.Name(tenantId, "sub")));
        Assert.Single(await ConnectionsAsync(tenantId));

        // The token appears in no response, log or audit row; the Ops row names the operator.
        var audit = await AdminQueryAsync(tenantId, "SELECT Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N''), ISNULL(ActorTier, N'') FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        var everything = string.Join("\n", _seen) + string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)) + string.Join("\n", audit.Select(r => string.Join("|", r)));
        Assert.DoesNotContain(token, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTwilioProvisioning.ParentToken, everything, StringComparison.Ordinal);
        var ops = Assert.Single(audit, r => (string)r[0]! == "Ops:ProvisionSms");
        Assert.Equal(h.Op.AccountId.ToString(), JsonDocument.Parse((string)ops[2]!).RootElement.GetProperty("Operator").GetString(), ignoreCase: true);
        Assert.Contains(audit, r => (string)r[0]! == "Insert" && (string)r[3]! == "Operator");
    }

    [Fact]
    public async Task Campaign_text_excludes_third_party_flow_by_default()
    {
        // Pure: the dealer's own consent capture only, unless allowlisted sources are passed.
        var own = CampaignRegistrationText.Build("Fake Motors");
        Assert.Contains("Fake Motors", own, StringComparison.Ordinal);
        Assert.DoesNotContain(CampaignRegistrationText.ThirdPartyMarker, own, StringComparison.Ordinal);
        Assert.Contains(CampaignRegistrationText.ThirdPartyMarker, CampaignRegistrationText.Build("Fake Motors", ["Fake Leads Co"]), StringComparison.Ordinal);

        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var path = $"/ops/tenants/{tenantId}/onboarding/sms/campaign-text";
        var text = (await SendAsync(h, HttpMethod.Get, path, null, HttpStatusCode.OK)).GetProperty("optInDescription").GetString()!;
        Assert.DoesNotContain(CampaignRegistrationText.ThirdPartyMarker, text, StringComparison.Ordinal);

        // An allowlisted source alone changes nothing: the override must be effective too.
        Guid sourceId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var source = new LeadSource { TenantId = tenantId, Name = "Fake Leads Co", Category = default };
            db.Add(source);
            await db.SaveChangesAsync();
            sourceId = source.Id;
        }
        await using (var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString))
        {
            ops.Add(new ThirdPartyConsentSource { TenantId = tenantId, LeadSourceId = sourceId, ApprovedAt = DateTime.UtcNow, ApprovedBy = "operator-test", Reason = "TEST" });
            await ops.SaveChangesAsync();
        }
        text = (await SendAsync(h, HttpMethod.Get, path, null, HttpStatusCode.OK)).GetProperty("optInDescription").GetString()!;
        Assert.DoesNotContain(CampaignRegistrationText.ThirdPartyMarker, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Fake Leads Co", text, StringComparison.Ordinal);

        await GrantAsync(tenantId, null, EntitlementKeys.SmsAllowThirdPartyLeadConsent, "true");
        text = (await SendAsync(h, HttpMethod.Get, path, null, HttpStatusCode.OK)).GetProperty("optInDescription").GetString()!;
        Assert.Contains(CampaignRegistrationText.ThirdPartyMarker, text, StringComparison.Ordinal);
        Assert.Contains("Fake Leads Co", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Number_purchase_creates_sender_and_inbound_address_atomically()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        // Not before the brand unit's messaging service is Done.
        var early = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal(OnboardingSteps.MessagingService, early.GetProperty("blockingStep").GetString());
        await BrandUnitLiveAsync(h, tenantId);
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        var serviceSid = TwilioProvisioning.ConfigValue(connection, "messagingServiceSid")!;

        var phone = TwilioTenantPhone();
        h.Twilio.Available.Add(phone);
        var result = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });
        Assert.Equal(phone, result.GetProperty("number").GetString());
        var number = Assert.Single(h.Twilio.Numbers.Values);
        Assert.Equal(TwilioProvisioning.Name(tenantId, "num1", rooftopA), number.FriendlyName);
        Assert.Contains(number.Sid, h.Twilio.Pools[serviceSid]);

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var sender = await db.Set<ProviderSender>().AsNoTracking().SingleAsync();
            Assert.Equal((rooftopA, connection.Id, ProviderChannel.Sms, phone, true, ProviderSenderStatus.Active),
                (sender.RooftopId, sender.ConnectionId, sender.Channel, sender.Address, sender.IsDefault, sender.Status));
            var address = await db.Set<InboundAddress>().AsNoTracking().SingleAsync(a => a.Kind == InboundAddressKind.Sms);
            Assert.Equal((rooftopA, phone, "crm"), (address.RooftopId, address.Address, address.Purpose));
            Assert.Equal(result.GetProperty("inboundAddressId").GetGuid(), address.Id);
        }
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Number))!;
        Assert.Equal((OnboardingStepStatus.Done, number.Sid), (step.Status, step.ProviderRef));

        // Atomic: the number is already some other rooftop's inbound address → no sender, no address, nothing half-made.
        var (otherTenant, otherRooftop, _) = await TenantAsync();
        var taken = TwilioTenantPhone();
        await Routing.AssignInboundAddressAsync(Sql, otherTenant, otherRooftop, "Sms", taken, "crm");
        h.Twilio.Available.Add(taken);
        var refused = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopB }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("number-already-assigned", refused.GetProperty("reasonCode").GetString());
        var collided = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopB, OnboardingSteps.Number))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, "number-already-assigned"), (collided.Status, collided.LastError));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.False(await db.Set<ProviderSender>().AnyAsync(s => s.RooftopId == rooftopB));
            Assert.False(await db.Set<InboundAddress>().AnyAsync(a => a.RooftopId == rooftopB));
        }

        // The sender pool must accept the number before the sender is created (Twilio 21711 otherwise); a retry reuses the bought number.
        var pooled = TwilioTenantPhone();
        var (t2, r2, _) = await TenantAsync();
        var h2 = await HostAsync();
        await BrandUnitLiveAsync(h2, t2);
        h2.Twilio.Available.Add(pooled);
        h2.Twilio.Intercept = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath.EndsWith("/PhoneNumbers", StringComparison.Ordinal)
            ? FakeTwilio.Json(HttpStatusCode.BadRequest, FakeTwilio.Error(21712, 400)) : null;
        var poolRefused = await ActAsync(h2, t2, "number", new { rooftopId = r2 }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Equal("twilio-21712", poolRefused.GetProperty("reasonCode").GetString());
        Assert.Equal((OnboardingStepStatus.ActionRequired, "twilio-21712"), ((await StepAsync(t2, OnboardingTrack.SmsRooftop, r2, OnboardingSteps.Number))!.Status,
            (await StepAsync(t2, OnboardingTrack.SmsRooftop, r2, OnboardingSteps.Number))!.LastError));
        await using (var db = TenantScope.Create(Sql, t2))
            Assert.False(await db.Set<ProviderSender>().AnyAsync());
        h2.Twilio.Intercept = null;
        Assert.Equal(pooled, (await ActAsync(h2, t2, "number", new { rooftopId = r2 })).GetProperty("number").GetString());
        Assert.Single(h2.Twilio.Numbers.Values);
        Assert.Single(h2.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/IncomingPhoneNumbers.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Numbers_per_rooftop_entitlement_enforced()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });

        // Default sms.numbersPerRooftop = 1: refused before anything is bought.
        var buys = h.Fake.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/IncomingPhoneNumbers.json", StringComparison.Ordinal));
        var refused = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("numbers-per-rooftop-exceeded", refused.GetProperty("reasonCode").GetString());
        Assert.Equal(buys, h.Fake.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/IncomingPhoneNumbers.json", StringComparison.Ordinal)));

        await GrantAsync(tenantId, rooftopA, EntitlementKeys.SmsNumbersPerRooftop, "2");
        var second = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });
        Assert.Contains(h.Twilio.Numbers.Values, n => n.FriendlyName == TwilioProvisioning.Name(tenantId, "num2", rooftopA));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var senders = await db.Set<ProviderSender>().AsNoTracking().Where(s => s.RooftopId == rooftopA).ToListAsync();
            Assert.Equal(2, senders.Count);
            Assert.Single(senders, s => s.IsDefault);
            Assert.False(senders.Single(s => s.Address == second.GetProperty("number").GetString()).IsDefault);
            Assert.Equal(2, await db.Set<InboundAddress>().CountAsync(a => a.RooftopId == rooftopA && a.Kind == InboundAddressKind.Sms));
        }
        await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(2, h.Twilio.Numbers.Count);

        // A disabled sender frees a slot, but its k is never reused: the next number is num3, not num2 again (fix round 1, M4).
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var first = await db.Set<ProviderSender>().SingleAsync(s => s.RooftopId == rooftopA && s.Address != second.GetProperty("number").GetString());
            first.Status = ProviderSenderStatus.Disabled;
            first.IsDefault = false;
            await db.SaveChangesAsync();
        }
        await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });
        Assert.Contains(h.Twilio.Numbers.Values, n => n.FriendlyName == TwilioProvisioning.Name(tenantId, "num3", rooftopA));
        Assert.Equal(3, h.Twilio.Numbers.Count);
        // A NANP area code only (fix round 1, M7).
        await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA, areaCode = "123" }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Reconciler_stores_campaign_throughput_from_twilio_mps()
    {
        // Plan 4 Task 14 (ruling 2): a polled campaign that reports an MPS stores MPS x 60 (rounded down) as the step's throughputPerMinute.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var profile = await ActAsync(h, tenantId, "business-profile", Profile());
        h.Twilio.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        var brand = await ActAsync(h, tenantId, "brand", new { });
        h.Twilio.Brands[brand.GetProperty("providerRef").GetString()!].Status = "APPROVED";
        await ReconcileAsync(h, tenantId);
        var campaign = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples() });
        var fake = h.Twilio.Campaigns[campaign.GetProperty("providerRef").GetString()!];

        // No rate limits yet: nothing stored (pacing uses the default 60).
        await ReconcileAsync(h, tenantId);
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, step.Status);
        Assert.Null(step.ConfigJson);

        // Still in review but already reporting 0.5 MPS: 30 per minute stored, the step keeps waiting.
        fake.Fields["mps"] = "0.5";
        _api.Time.Advance(TimeSpan.FromMinutes(15));
        await ReconcileAsync(h, tenantId);
        step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, step.Status);
        Assert.Equal(30, DealerPlatform.Crm.Campaigns.BrandThroughput.Read(step.ConfigJson, out _));
        Assert.Equal(DealerPlatform.Crm.Campaigns.BrandThroughput.SourceTwilio, DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOf(step.ConfigJson));

        // Verified at 4.5 MPS: Done with 270 per minute.
        fake.Fields["mps"] = "4.5";
        fake.Status = "VERIFIED";
        _api.Time.Advance(TimeSpan.FromMinutes(15));
        await ReconcileAsync(h, tenantId);
        step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal((OnboardingStepStatus.Done, OnboardingReconcilerJobHandler.Actor), (step.Status, step.UpdatedByName));
        Assert.Equal(270, DealerPlatform.Crm.Campaigns.BrandThroughput.Read(step.ConfigJson, out var invalid));
        Assert.False(invalid);

        // The ops overview shows it on the campaign step.
        var overview = await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{tenantId}/onboarding", null, HttpStatusCode.OK);
        var campaignStep = overview.GetProperty("tracks").EnumerateArray().Single(t => t.GetProperty("track").GetString() == "SmsBrand")
            .GetProperty("units").EnumerateArray().Single(u => u.GetProperty("rooftopId").ValueKind == JsonValueKind.Null)
            .GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == OnboardingSteps.Campaign);
        Assert.Equal(270, campaignStep.GetProperty("throughputPerMinute").GetInt32());
    }

    [Fact]
    public async Task Reconciler_never_overwrites_an_operator_set_throughput()
    {
        // Fix round 1 (M3): the operator's value wins over Twilio's.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var fake = await CampaignWaitingAsync(h, tenantId);
        var onboarding = h.Services.GetRequiredService<OnboardingService>();
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await onboarding.SetCampaignThroughputAsync(db, tenantId, null, 500,
                DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOperator, "operator-test", null, default));

        fake.Fields["mps"] = "4";
        fake.Status = "VERIFIED";
        await ReconcileAsync(h, tenantId);

        var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal(OnboardingStepStatus.Done, step.Status);
        Assert.Equal(500, DealerPlatform.Crm.Campaigns.BrandThroughput.Read(step.ConfigJson, out _));
        Assert.Equal(DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOperator, DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOf(step.ConfigJson));

        // A Twilio-sourced value is replaced by an operator's, and an operator's by another operator's.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await onboarding.SetCampaignThroughputAsync(db, tenantId, null, 90,
                DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOperator, "operator-test", null, default));
        Assert.Equal(90, DealerPlatform.Crm.Campaigns.BrandThroughput.Read(
            (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!.ConfigJson, out _));
    }

    [Fact]
    public async Task Campaign_action_stores_throughput_when_it_finds_a_verified_campaign()
    {
        // Fix round 1 (M2): the campaign action's look-up path (a campaign already at Twilio) stores the MPS as the reconciler does.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var fake = await CampaignWaitingAsync(h, tenantId);
        // The step needs attention (as after an unknown outcome or a rejection), so the next campaign call looks Twilio up first.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await h.Services.GetRequiredService<OnboardingService>().SetAsync(db, tenantId, OnboardingTrack.SmsBrand,
                null, OnboardingSteps.Campaign, OnboardingStepStatus.InProgress, null, null, "test", default));
        fake.Fields["mps"] = "2";
        fake.Status = "VERIFIED";

        var result = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples() });

        Assert.Equal("Done", result.GetProperty("status").GetString());
        Assert.Single(h.Twilio.Campaigns);
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign))!;
        Assert.Equal(120, DealerPlatform.Crm.Campaigns.BrandThroughput.Read(step.ConfigJson, out _));
        Assert.Equal(DealerPlatform.Crm.Campaigns.BrandThroughput.SourceTwilio, DealerPlatform.Crm.Campaigns.BrandThroughput.SourceOf(step.ConfigJson));
    }

    /// <summary>Provisions the group's unit up to a campaign WaitingOnProvider at the fake; returns the fake campaign.</summary>
    private async Task<FakeTwilioProvisioning.Obj> CampaignWaitingAsync(Host h, Guid tenantId)
    {
        await ActAsync(h, tenantId, "subaccount", new { });
        var profile = await ActAsync(h, tenantId, "business-profile", Profile());
        h.Twilio.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        var brand = await ActAsync(h, tenantId, "brand", new { });
        h.Twilio.Brands[brand.GetProperty("providerRef").GetString()!].Status = "APPROVED";
        await ReconcileAsync(h, tenantId);
        var campaign = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples() });
        Assert.Equal("WaitingOnProvider", campaign.GetProperty("status").GetString());
        return h.Twilio.Campaigns[campaign.GetProperty("providerRef").GetString()!];
    }

    [Fact]
    public async Task Reconciler_moves_brand_to_done_or_action_required()
    {
        var (tenantId, _, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var profile = await ActAsync(h, tenantId, "business-profile", Profile());
        // Not edited while Twilio reviews it (fix round 1, M5).
        var etag = "\"" + Convert.ToBase64String((byte[])(await AdminScalarAsync(tenantId,
            "SELECT RowVersion FROM integration.MessagingBusinessProfile WHERE TenantId = @t", ("@t", tenantId)))!) + "\"";
        var inReview = await ActAsync(h, tenantId, "business-profile", Profile(), HttpStatusCode.Conflict, ProvisioningFailed, ifMatch: etag);
        Assert.Equal("business-profile-in-review", inReview.GetProperty("reasonCode").GetString());
        // The plain PUT is refused too (fix round 2), and the stored profile is unchanged.
        var put = await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(), HttpStatusCode.Conflict, ProvisioningFailed,
            ifMatch: etag);
        Assert.Equal("business-profile-in-review", put.GetProperty("reasonCode").GetString());
        Assert.Equal(etag, "\"" + Convert.ToBase64String((byte[])(await AdminScalarAsync(tenantId,
            "SELECT RowVersion FROM integration.MessagingBusinessProfile WHERE TenantId = @t", ("@t", tenantId)))!) + "\"");
        // Scheduled only now that a step waits on Twilio, 15 minutes out.
        var due = await ReconcileDueAsync(tenantId);
        Assert.NotNull(due);
        Assert.InRange(due.Value - _api.Time.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
        h.Twilio.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        var brand = await ActAsync(h, tenantId, "brand", new { });
        Assert.Equal("WaitingOnProvider", brand.GetProperty("status").GetString());
        var brandSid = brand.GetProperty("providerRef").GetString()!;

        // Still pending: stays waiting, next run 15 minutes on.
        _api.Time.Advance(TimeSpan.FromMinutes(1));
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand))!.Status);
        Assert.InRange((await ReconcileDueAsync(tenantId))!.Value - _api.Time.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));

        // Approved: Done, and nothing left waiting, so the job stops.
        h.Twilio.Brands[brandSid].Status = "APPROVED";
        await ReconcileAsync(h, tenantId);
        var done = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand))!;
        Assert.Equal((OnboardingStepStatus.Done, brandSid, OnboardingReconcilerJobHandler.Actor), (done.Status, done.ProviderRef, done.UpdatedByName));
        Assert.Null(await ReconcileDueAsync(tenantId));

        // A separate-EIN rooftop's brand fails: ActionRequired with Twilio's code only, never its free text.
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        var rooftopProfile = await ActAsync(h, tenantId, "business-profile", new { rooftopId = rooftopB });
        h.Twilio.CustomerProfiles[rooftopProfile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        var failing = await ActAsync(h, tenantId, "brand", new { rooftopId = rooftopB });
        var failed = h.Twilio.Brands[failing.GetProperty("providerRef").GetString()!];
        failed.Status = "FAILED";
        failed.ErrorCode = "30794";
        await ReconcileAsync(h, tenantId);
        var rejected = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.Brand))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, "brand-failed:30794"), (rejected.Status, rejected.LastError));
        Assert.Null(await ReconcileDueAsync(tenantId));

        // A rejected Trust Hub profile likewise.
        var (t2, _, _) = await TenantAsync();
        await ActAsync(h, t2, "subaccount", new { });
        var p2 = await ActAsync(h, t2, "business-profile", Profile());
        h.Twilio.CustomerProfiles[p2.GetProperty("providerRef").GetString()!].Status = "twilio-rejected";
        await ReconcileAsync(h, t2);
        Assert.Equal("trust-hub-rejected", (await StepAsync(t2, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.LastError);

        var errors = string.Join("\n", (await AdminQueryAsync(tenantId, "SELECT ISNULL(LastError, N'') FROM integration.MessagingOnboarding WHERE TenantId = @t", ("@t", tenantId)))
            .Select(r => (string)r[0]!));
        AssertNoPii(errors);
        AssertNoPii(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)));
    }

    [Fact]
    public async Task Separate_subaccount_entitlement_creates_rooftop_subaccount()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var group = Assert.Single(await ConnectionsAsync(tenantId));

        // A rooftop with no business profile is not a brand unit.
        var refused = await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("not-a-brand-unit", refused.GetProperty("reasonCode").GetString());

        // By default an EIN rooftop stays in the group's subaccount: its own connection (for its own messaging service), the same subaccount.
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        var shared = (await ConnectionsAsync(tenantId)).Single(c => c.RooftopId == rooftopB);
        Assert.Equal(SubaccountSid(group), SubaccountSid(shared));
        Assert.Equal(ProviderConnectionStatus.Active, shared.Status);
        Assert.Single(h.Twilio.Accounts.Values);
        var token = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, shared.Id, shared.SecretVersion, default);
        Assert.Equal(h.Twilio.Accounts[SubaccountSid(group)].Fields["auth_token"], token.TwilioAuthToken);

        // With sms.separateSubaccount for the rooftop: a subaccount of its own.
        var (t2, _, b2) = await TenantAsync();
        await GrantAsync(t2, b2, EntitlementKeys.SmsSeparateSubaccount, "true");
        await ActAsync(h, t2, "subaccount", new { });
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{t2}/onboarding/business-profile", Profile(b2), HttpStatusCode.OK);
        await ActAsync(h, t2, "subaccount", new { rooftopId = b2 });
        var own = Assert.Single(h.Twilio.AccountsNamed(TwilioProvisioning.Name(t2, "sub", b2)));
        var connections = await ConnectionsAsync(t2);
        Assert.Equal(own.Sid, SubaccountSid(connections.Single(c => c.RooftopId == b2)));
        Assert.NotEqual(SubaccountSid(connections.Single(c => c.RooftopId == null)), own.Sid);
        var ownToken = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(t2, connections.Single(c => c.RooftopId == b2).Id, 1, default);
        Assert.Equal(own.Fields["auth_token"], ownToken.TwilioAuthToken);
    }

    // ---- idempotency (ruling 1) -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Timed_out_number_purchase_then_retry_buys_exactly_one_number()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        var phone = TwilioTenantPhone();
        h.Twilio.Available.Add(phone);
        // Twilio buys the number, then the call times out: an outcome the client cannot know.
        h.Twilio.FailAfterApply = seen => seen.Uri.AbsolutePath.EndsWith("/IncomingPhoneNumbers.json", StringComparison.Ordinal)
            ? new TaskCanceledException("simulated timeout") : null;
        var unknown = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA }, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(TwilioProvisioning.OutcomeUnknown, unknown.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Number))!;
        Assert.Equal((OnboardingStepStatus.InProgress, TwilioProvisioning.OutcomeUnknown, TwilioProvisioning.Name(tenantId, "num1", rooftopA)),
            (step.Status, step.LastError, step.ProviderRef));
        Assert.Single(h.Twilio.Numbers.Values);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.False(await db.Set<ProviderSender>().AnyAsync());

        // The retry lists the subaccount's numbers by FriendlyName first and reuses the one bought: exactly one purchase, ever.
        h.Twilio.FailAfterApply = null;
        h.Twilio.Available.Add(TwilioTenantPhone());
        var retried = await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });
        Assert.Equal(phone, retried.GetProperty("number").GetString());
        Assert.Single(h.Twilio.Numbers.Values);
        Assert.Single(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/IncomingPhoneNumbers.json", StringComparison.Ordinal));
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Number))!.Status);
    }

    [Fact]
    public async Task Unknown_create_outcomes_are_looked_up_never_created_twice()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        // The subaccount create times out after Twilio made it; the retry finds it by FriendlyName.
        h.Twilio.FailAfterApply = seen => seen.Uri.AbsolutePath == "/2010-04-01/Accounts.json" ? new HttpRequestException("reset", new IOException()) : null;
        await ActAsync(h, tenantId, "subaccount", new { }, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Empty(await ConnectionsAsync(tenantId));
        h.Twilio.FailAfterApply = null;
        await ActAsync(h, tenantId, "subaccount", new { });
        Assert.Single(h.Twilio.AccountsNamed(TwilioProvisioning.Name(tenantId, "sub")));

        // The customer profile create returns garbage (2xx, not JSON); the step stays InProgress, the retry reuses the profile.
        h.Twilio.Intercept = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath == "/v1/CustomerProfiles" && h.Twilio.CustomerProfiles.IsEmpty
            ? Garbled(h, seen) : null;
        await ActAsync(h, tenantId, "business-profile", Profile(), HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal((OnboardingStepStatus.InProgress, TwilioProvisioning.OutcomeUnknown),
            ((await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.Status,
             (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.LastError));
        h.Twilio.Intercept = null;
        var etag = "\"" + Convert.ToBase64String((byte[])(await AdminScalarAsync(tenantId,
            "SELECT p.RowVersion FROM integration.MessagingBusinessProfile p WHERE p.TenantId = @t", ("@t", tenantId)))!) + "\"";
        // Resubmitting with the profile again needs If-Match on the stored profile; without a body it reuses the stored one.
        await ActAsync(h, tenantId, "business-profile", Profile(), HttpStatusCode.PreconditionRequired);
        await ActAsync(h, tenantId, "business-profile", Profile(), ifMatch: etag);
        Assert.Single(h.Twilio.CustomerProfiles.Values);
        Assert.Equal(2, h.Twilio.EndUsers.Count);
        Assert.Single(h.Twilio.Addresses.Values);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.Status);
        // Called again while waiting: nothing is created or submitted.
        var before = h.Fake.Requests.Count(r => r.Method == HttpMethod.Post);
        await ActAsync(h, tenantId, "business-profile", new { });
        Assert.Equal(before, h.Fake.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    /// <summary>Lets the fake create the profile, then answers a 2xx that is not JSON.</summary>
    private static HttpResponseMessage Garbled(Host h, FakeTwilio.Seen seen)
    {
        h.Twilio.Intercept = null;
        Assert.NotNull(h.Twilio.TryHandle(seen));
        return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("<html>gateway</html>") };
    }

    // ---- configuration, credentials, impersonation (rulings 3 and 6, carried 2) --------------------------------------------------------------

    [Fact]
    public async Task Provisioning_requires_parent_credentials()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync(parent: false);
        foreach (var (action, body) in new (string, object)[] { ("subaccount", new { }), ("business-profile", new { }), ("brand", new { }), ("number", new { rooftopId = rooftopA }) })
        {
            var problem = await ActAsync(h, tenantId, action, body, HttpStatusCode.ServiceUnavailable, "https://dealer-platform/errors/twilio-parent-not-configured");
            Assert.Equal(TwilioProvisioning.ParentNotConfigured, problem.GetProperty("reasonCode").GetString());
        }
        Assert.Empty(h.Fake.Requests);
    }

    [Fact]
    public async Task Twilio_401_marks_step_action_required_and_connection_auth_failed()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        // Twilio no longer accepts the stored subaccount token.
        h.Twilio.Accounts[SubaccountSid(connection)].Fields["auth_token"] = "fake-rotated-at-twilio-9999";
        var failed = await ActAsync(h, tenantId, "business-profile", Profile(), HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(TwilioProvisioning.AuthFailedCode, failed.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!;
        Assert.Equal((OnboardingStepStatus.ActionRequired, TwilioProvisioning.AuthFailedCode), (step.Status, step.LastError));
        var after = Assert.Single(await ConnectionsAsync(tenantId));
        Assert.Equal((ProviderConnectionStatus.AuthFailed, TwilioProvisioning.AuthFailedCode), (after.Status, after.LastError));

        // The parent refusing its own credentials is reported, never stored on a connection.
        var (t2, _, _) = await TenantAsync();
        h.Twilio.Intercept = seen => seen.Uri.AbsolutePath.StartsWith("/2010-04-01/Accounts.json", StringComparison.Ordinal)
            ? FakeTwilio.Json(HttpStatusCode.Unauthorized, FakeTwilio.Error(20003, 401)) : null;
        var parent = await ActAsync(h, t2, "subaccount", new { }, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(TwilioProvisioning.ParentAuthFailedCode, parent.GetProperty("reasonCode").GetString());
        Assert.Empty(await ConnectionsAsync(t2));
    }

    [Fact]
    public async Task Provisioning_refuses_secret_reads_while_impersonating()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        // Over HTTP the operator group already refuses an impersonating session.
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms/subaccount", new { }, HttpStatusCode.Forbidden, impersonate: tenantId);
        await ActAsync(h, tenantId, "subaccount", new { });
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(), HttpStatusCode.OK);

        // And the provisioning service reads secrets only through the guarded reader: refused, nothing called at Twilio.
        var sp = h.Services;
        var reader = new ConnectionSecretReader(sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IFieldEncryptor>(),
            new MemoryCache(new MemoryCacheOptions()), sp.GetRequiredService<ILogger<ConnectionSecretReader>>(), new DenySecrets());
        var provisioning = new TwilioProvisioning(sp.GetRequiredService<TwilioProvisioningClient>(), sp.GetRequiredService<ProviderConnectionService>(),
            sp.GetRequiredService<ProviderWebhookRouteService>(), reader, sp.GetRequiredService<OnboardingService>(), sp.GetRequiredService<MessageService>(),
            sp.GetRequiredService<IConfiguration>(), _api.Time, sp.GetRequiredService<ILogger<TwilioProvisioning>>());
        var calls = h.Fake.Requests.Count;
        await using var db = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        var result = Assert.IsType<ProvisioningResult.Problem>(await provisioning.BusinessProfileAsync(db, tenantId, null, null, null, "Corporation", "test", default));
        Assert.Equal((ProvisioningProblemKind.Forbidden, "secret-access-denied"), (result.Kind, result.ReasonCode));
        Assert.Equal(calls, h.Fake.Requests.Count);
    }

    private sealed class DenySecrets : ISecretAccessGuard
    {
        public bool MayReadSecrets => false;
    }

    // ---- the full path, test send and no personal data (rulings 2, 4; carried 3, 5, 7) ------------------------------------------------------

    [Fact]
    public async Task Full_provisioning_then_test_send_through_the_normal_path_without_personal_data()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Sms); // the sms.included entitlement (and the group's SmsBrand rows)
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            // EnableMessagingAsync marked the group's steps Done; this test provisions them for real.
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new DealerPlatform.Data.Platform.TenantSetting { TenantId = tenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = "America/New_York" });
            await db.SaveChangesAsync();
        }
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        // The campaign went out with the dealer's own consent capture only (U-P4-7) and samples naming the brand.
        var campaign = Assert.Single(h.Twilio.Campaigns.Values);
        Assert.DoesNotContain(CampaignRegistrationText.ThirdPartyMarker, campaign.Fields["MessageFlow"], StringComparison.Ordinal);
        Assert.Contains(LegalName, campaign.Fields["MessageFlow"], StringComparison.Ordinal);
        // The profile reached Twilio (end users carry it), and only Twilio.
        Assert.Contains(h.Twilio.EndUsers.Values, e => e.Fields["Attributes"].Contains(EinDigits, StringComparison.Ordinal));

        var phone = TwilioTenantPhone();
        h.Twilio.Available.Add(phone);
        await ActAsync(h, tenantId, "number", new { rooftopId = rooftopA });

        // The test send waits for the operator's carrier opt-out confirmation (the brand track's last, manual step).
        var to = "+1555" + Random.Shared.Next(2_000_000, 9_999_999);
        var blocked = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal(OnboardingSteps.CarrierOptOut, blocked.GetProperty("blockingStep").GetString());
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms-brand/carrier-optout", new { status = "Done", reason = "Opt-out handling verified" },
            HttpStatusCode.OK);

        // Then a customer with that phone and an SMS opt-in (Transactional accepts any basis).
        await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, ProvisioningFailed);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Test", "Recipient", phones: [to]);
        var noConsent = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(ConsentPolicy.SmsNoOptIn, noConsent.GetProperty("reasonCode").GetString());
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = to, Status = ConsentStatus.OptIn, Source = "test",
                CapturedAt = _api.Time.GetUtcNow().UtcDateTime.AddDays(-1), Basis = ConsentBasis.Verbal, CapturedBy = ConsentCapturedBy.Dealer,
            });
            await db.SaveChangesAsync();
        }
        var queued = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to });
        var messageId = queued.GetProperty("messageId").GetGuid();
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.WaitingOnProvider, messageId.ToString("D")), (step.Status, step.ProviderRef));

        // The Workers send it through the normal claim (the gate lets exactly this message through before the channel is live).
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        }
        var sent = Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath.EndsWith("/Messages.json", StringComparison.Ordinal) && r.Method == HttpMethod.Post);
        Assert.Equal(phone, sent.Form["From"]);
        Assert.Equal(to, sent.Form["To"]);

        // Any other message is still held back: the channel is not live.
        Guid other;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var result = await h.Services.GetRequiredService<MessageService>().QueueAsync(db,
                new SendMessageInput(customerId, rooftopA, ContactChannel.Sms, to, null, "Another transactional text from the store.", null),
                MessagePurpose.Transactional, new HashSet<Guid> { rooftopA }, default);
            other = result.MessageId!.Value;
        }
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Failed, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, other, default));

        // Sent is not enough; delivered (the status callback's job) completes the step at the next reconcile.
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!.Status);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var message = await db.Set<Message>().SingleAsync(m => m.Id == messageId);
            message.DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!.Status);
        Assert.Null(await ReconcileDueAsync(tenantId));

        // Patch after re-review (N3): a re-run while the rooftop is not live yet (test-send Done, live not): back to WaitingOnProvider, so the
        // gate's onboarding exemption lets exactly the new text through; delivered, the reconciler makes it Done again.
        var notLive = (await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to })).GetProperty("messageId").GetGuid();
        step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.WaitingOnProvider, notLive.ToString("D"), (string?)null), (step.Status, step.ProviderRef, step.LastError));
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, notLive, default));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == notLive)).DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!.Status);
        Assert.Null(await ReconcileDueAsync(tenantId));

        // Final fix wave (F1): the rooftop goes live; a test-send re-run never takes it down. The step stays Done and follows the new text
        // (test-send-pending); a failed delivery is only its LastError; a delivered one clears it.
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms-rooftop/live", new { rooftopId = rooftopA, status = "Done", reason = "Test text delivered" },
            HttpStatusCode.OK);
        async Task<bool> SmsLiveAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            return await h.Services.GetRequiredService<IChannelLiveStatus>().IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Sms, default);
        }
        Assert.True(await SmsLiveAsync());
        foreach (var (outcome, expected) in new[] { (DeliveryStatus.Failed, "test-send-failed:30003"), (DeliveryStatus.Delivered, (string?)null) })
        {
            var rerun = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to });
            var rerunId = rerun.GetProperty("messageId").GetGuid();
            step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!;
            Assert.Equal((OnboardingStepStatus.Done, rerunId.ToString("D"), OnboardingReconcilerJobHandler.TestSendPending), (step.Status, step.ProviderRef, step.LastError));
            Assert.True(await SmsLiveAsync());
            Assert.NotNull(await ReconcileDueAsync(tenantId));
            await ReconcileAsync(h, tenantId);
            Assert.Equal(OnboardingReconcilerJobHandler.TestSendPending, (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!.LastError);
            await using (var db = TenantScope.Create(Sql, tenantId))
            {
                var message = await db.Set<Message>().SingleAsync(m => m.Id == rerunId);
                message.DeliveryStatus = outcome;
                message.ProviderFailureCode = outcome == DeliveryStatus.Failed ? "30003" : null;
                await db.SaveChangesAsync();
            }
            await ReconcileAsync(h, tenantId);
            step = (await StepAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.TestSend))!;
            Assert.Equal((OnboardingStepStatus.Done, expected), (step.Status, step.LastError));
            Assert.True(await SmsLiveAsync());
            Assert.Null(await ReconcileDueAsync(tenantId));
        }

        // No personal data or provider text in responses, logs, audit rows or step errors; the step rows say who moved them.
        var audit = string.Join("\n", (await AdminQueryAsync(tenantId,
            "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N'') FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))
            .Select(r => string.Join(" | ", r)));
        var steps = await AdminQueryAsync(tenantId, "SELECT ISNULL(LastError, N''), UpdatedByName FROM integration.MessagingOnboarding WHERE TenantId = @t", ("@t", tenantId));
        AssertNoPii(string.Join("\n", _seen));
        AssertNoPii(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)));
        AssertNoPii(string.Join("\n", steps.Select(r => (string)r[0]!)));
        Assert.Contains(steps, r => string.Equals((string)r[1]!, h.Op.AccountId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(steps, r => (string)r[1]! == OnboardingReconcilerJobHandler.Actor);
        // The legal name is a plain, audited column (the business's public registration name); nothing else of the profile is.
        foreach (var value in new[] { EinDigits, Ein, Street, City, FirstName, LastName, ContactEmail, "5550108812", "fake reason", "fake text", "fake error" })
            Assert.DoesNotContain(value, audit, StringComparison.OrdinalIgnoreCase);
    }

    // ---- carried requirements 1 and 4 ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task PutSecret_conflict_in_caller_transaction_leaves_no_orphan_version()
    {
        var (tenantId, _, _) = await TenantAsync();
        var connections = _api.Services.GetRequiredService<ProviderConnectionService>();
        Guid connectionId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            connectionId = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, tenantId, null, ProviderKind.Twilio, ProviderChannel.Sms, null, default)).ConnectionId;
            Assert.IsType<ConnectionWriteResult.Ok>(await connections.PutSecretAsync(db, tenantId, connectionId,
                new ProviderCredentials("fake-token-version-one", null, null, null), "test", default));
        }

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            // The caller holds the row (tracked), then someone else changes it: the caller's write loses the race.
            var stale = await db.Set<ProviderConnection>().SingleAsync(c => c.Id == connectionId);
            var other = await db.Set<DealerPlatform.Data.Platform.Rooftop>().FirstAsync();
            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
                await Db.ExecAsync(admin, "UPDATE integration.ProviderConnection SET LastError = N'touched' WHERE Id = @c", ("@c", connectionId));
            Assert.IsType<ConnectionWriteResult.PreconditionFailed>(await connections.PutSecretAsync(db, tenantId, connectionId,
                new ProviderCredentials("fake-token-version-two", null, null, null), "test", stale.RowVersion, default));
            // Final fix wave (T11): only the stale connection row is detached; the caller's other tracked entities stay tracked.
            Assert.Equal(EntityState.Detached, db.Entry(stale).State);
            Assert.Equal(EntityState.Unchanged, db.Entry(other).State);
            // Even a caller that goes on to commit leaves nothing of the lost write.
            await tx.CommitAsync();
        }

        var versions = await AdminQueryAsync(tenantId,
            "SELECT Version, CASE WHEN RetiredAt IS NULL THEN 1 ELSE 0 END FROM integration.ProviderConnectionSecret WHERE TenantId = @t AND ConnectionId = @c ORDER BY Version",
            ("@t", tenantId), ("@c", connectionId));
        Assert.Equal([1], versions.Select(r => (int)r[0]!));
        Assert.Equal(1, versions.Single()[1]);
    }

    [Fact]
    public async Task One_current_secret_version_per_connection_is_enforced()
    {
        var (tenantId, _, _) = await TenantAsync();
        var connections = _api.Services.GetRequiredService<ProviderConnectionService>();
        Guid connectionId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            connectionId = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, tenantId, null, ProviderKind.Twilio, ProviderChannel.Sms, null, default)).ConnectionId;
            Assert.IsType<ConnectionWriteResult.Ok>(await connections.PutSecretAsync(db, tenantId, connectionId,
                new ProviderCredentials("fake-token-version-one", null, null, null), "test", default));
        }
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var e = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Db.ExecAsync(admin, """
            INSERT integration.ProviderConnectionSecret (Id, TenantId, ConnectionId, Version, Ciphertext, EncryptionKeyId, RetiredAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @c, 2, 0x00, N'k', NULL, SYSUTCDATETIME(), SYSUTCDATETIME())
            """, ("@t", tenantId), ("@c", connectionId)));
        Assert.True(e.Number is 2601 or 2627, $"expected a unique violation, got {e.Number}");
        Assert.Contains("UX_ProviderConnectionSecret_Current", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Revert_refused_while_provider_objects_exist_or_brand_submitted()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        var revertB = $"/ops/tenants/{tenantId}/onboarding/sms-brand/{rooftopB}/revert";

        // A rooftop with no rows: a no-op 204 that audits nothing.
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms-brand/{rooftopA}/revert", new { reason = "nothing there" }, HttpStatusCode.NoContent);
        Assert.Equal(0, await AdminScalarAsync(tenantId, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:RevertBrandUnit'", ("@t", tenantId)));

        // Submitted to Trust Hub: the profile step has a ProviderRef.
        await ActAsync(h, tenantId, "subaccount", new { });
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        await ActAsync(h, tenantId, "business-profile", new { rooftopId = rooftopB });
        var objects = await SendAsync(h, HttpMethod.Post, revertB, new { reason = "r" }, HttpStatusCode.Conflict, BrandSubmitted);
        Assert.Equal(OnboardingService.RevertProviderObjects, objects.GetProperty("reasonCode").GetString());

        // The brand being registered (InProgress or WaitingOnProvider): refused for that.
        var service = h.Services.GetRequiredService<OnboardingService>();
        foreach (var status in new[] { OnboardingStepStatus.InProgress, OnboardingStepStatus.WaitingOnProvider })
        {
            await using (var db = TenantScope.Create(Sql, tenantId))
                Assert.IsType<OnboardingWriteResult.Ok>(await service.SetAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.Brand, status, null, null, "test", default));
            var inProgress = await SendAsync(h, HttpMethod.Post, revertB, new { reason = "r" }, HttpStatusCode.Conflict, BrandSubmitted);
            Assert.Equal(OnboardingService.RevertBrandInProgress, inProgress.GetProperty("reasonCode").GetString());
        }
        Assert.Equal(0, await AdminScalarAsync(tenantId, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:RevertBrandUnit'", ("@t", tenantId)));

        // A unit with rows but no provider objects: If-Match required (428), a stale one refused (412).
        var (t2, _, b2) = await TenantAsync();
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{t2}/onboarding/business-profile", Profile(b2), HttpStatusCode.OK);
        var revert2 = $"/ops/tenants/{t2}/onboarding/sms-brand/{b2}/revert";
        await SendAsync(h, HttpMethod.Post, revert2, new { reason = "r" }, HttpStatusCode.PreconditionRequired);
        await SendAsync(h, HttpMethod.Post, revert2, new { reason = "r" }, HttpStatusCode.PreconditionFailed, ifMatch: "\"AAAAAAAAAAA=\"");
        Assert.Equal(1, await AdminScalarAsync(t2, "SELECT COUNT(*) FROM integration.MessagingOnboarding WHERE TenantId = @t AND RooftopId = @r", ("@t", t2), ("@r", b2)));
    }

    // ---- fix round 1 ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Campaign_per_rooftop_is_deferred_and_cannot_be_granted()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        var grants = $"/ops/tenants/{tenantId}/entitlements";
        object Grant(string value) => new
        {
            rooftopId = rooftopA, key = EntitlementKeys.SmsCampaignPerRooftop, value, effectiveFrom = DateTime.UtcNow.AddDays(-1), contractRef = "TEST", reason = "test",
        };
        var refused = await SendAsync(h, HttpMethod.Post, grants, Grant("true"), HttpStatusCode.Conflict, "https://dealer-platform/errors/not-supported-yet");
        Assert.Equal("not-supported-yet", refused.GetProperty("reasonCode").GetString());
        await SendAsync(h, HttpMethod.Post, grants, Grant("false"), HttpStatusCode.Created);
        Assert.False(EntitlementCatalog.All[EntitlementKeys.SmsCampaignPerRooftop].Supported);

        // A period granted some other way (it predates the refusal) still meets the campaign action's 409.
        await GrantAsync(tenantId, rooftopB, EntitlementKeys.SmsCampaignPerRooftop, "true");
        var deferred = await ActAsync(h, tenantId, "campaign", new { rooftopId = rooftopB, useCase = "MIXED", sampleMessages = Samples() },
            HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("campaign-per-rooftop-not-supported", deferred.GetProperty("reasonCode").GetString());
        var notUnit = await ActAsync(h, tenantId, "campaign", new { rooftopId = rooftopA, useCase = "MIXED", sampleMessages = Samples() },
            HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("not-a-brand-unit", notUnit.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Revert_refused_while_rooftop_connection_active_or_outcome_unknown()
    {
        var (tenantId, _, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        // No step has a ProviderRef, but the rooftop's sending now goes through its own (Active) connection: reverting would strand it.
        var revert = $"/ops/tenants/{tenantId}/onboarding/sms-brand/{rooftopB}/revert";
        var refused = await SendAsync(h, HttpMethod.Post, revert, new { reason = "r" }, HttpStatusCode.Conflict, BrandSubmitted);
        Assert.Equal(OnboardingService.RevertProviderObjects, refused.GetProperty("reasonCode").GetString());

        // Once the operator disables that connection, the unit reverts.
        var rooftopConnection = (await ConnectionsAsync(tenantId)).Single(c => c.RooftopId == rooftopB);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<ConnectionWriteResult.Ok>(await h.Services.GetRequiredService<ProviderConnectionService>()
                .SetStatusAsync(db, rooftopConnection.Id, ProviderConnectionStatus.Disabled, null, default));
        var etag = "\"" + Convert.ToBase64String((byte[])(await AdminScalarAsync(tenantId,
            "SELECT RowVersion FROM integration.MessagingOnboarding WHERE TenantId = @t AND RooftopId = @r AND Step = N'business-profile'",
            ("@t", tenantId), ("@r", rooftopB)))!) + "\"";
        await SendAsync(h, HttpMethod.Post, revert, new { reason = "r" }, HttpStatusCode.NoContent, ifMatch: etag);

        // A create whose outcome is unknown may have made a real Trust Hub object: refused too.
        var (t2, _, b2) = await TenantAsync();
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{t2}/onboarding/business-profile", Profile(b2), HttpStatusCode.OK);
        await using (var db = TenantScope.Create(Sql, t2))
            Assert.IsType<OnboardingWriteResult.Ok>(await h.Services.GetRequiredService<OnboardingService>().SetAsync(db, t2, OnboardingTrack.SmsBrand, b2,
                OnboardingSteps.BusinessProfile, OnboardingStepStatus.InProgress, null, TwilioProvisioning.OutcomeUnknown, "test", default));
        var unknown = await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{t2}/onboarding/sms-brand/{b2}/revert", new { reason = "r" },
            HttpStatusCode.Conflict, BrandSubmitted);
        Assert.Equal(OnboardingService.RevertProviderObjects, unknown.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Messaging_service_rerun_switches_key_only_after_twilio_confirms()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var service = Assert.Single(h.Twilio.Services.Values);
        var servicePath = "/v1/Services/" + service.Sid;
        var key0 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.Contains(key0, service.Fields["inbound_request_url"], StringComparison.Ordinal);

        // Twilio refuses the update: the live key stays active, Twilio keeps its URLs, the step stays Done with the reason.
        h.Twilio.Intercept = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath == servicePath
            ? FakeTwilio.Json(HttpStatusCode.BadRequest, FakeTwilio.Error(20001, 400)) : null;
        var failed = await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Equal("webhook-update-failed", failed.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
        Assert.Equal((OnboardingStepStatus.Done, "webhook-update-failed"), (step.Status, step.LastError));
        Assert.Equal(key0, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
        Assert.Contains(key0, service.Fields["inbound_request_url"], StringComparison.Ordinal);
        h.Twilio.Intercept = null;

        // Twilio applies it but the reply is lost: a read of the service confirms the new URLs, so the new key is promoted.
        h.Twilio.FailAfterApply = seen => seen.Uri.AbsolutePath == servicePath ? new TaskCanceledException("simulated timeout") : null;
        // F2: the read-back compares the URLs without their fragment (Twilio's connection overrides), whether Twilio echoes it or not.
        h.Twilio.Intercept = seen => seen.Method == HttpMethod.Get && seen.Uri.AbsolutePath == servicePath
            ? FakeTwilio.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["sid"] = service.Sid, ["inbound_request_url"] = TwilioSmsProvider.WithoutFragment(service.Fields["inbound_request_url"]),
                ["status_callback"] = TwilioSmsProvider.WithoutFragment(service.Fields["status_callback"]),
            }))
            : null;
        await ActAsync(h, tenantId, "messaging-service", new { });
        h.Twilio.FailAfterApply = null;
        h.Twilio.Intercept = null;
        var key1 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.NotEqual(key0, key1);
        Assert.Contains(key1, service.Fields["inbound_request_url"], StringComparison.Ordinal);
        Assert.Contains(key1, service.Fields["status_callback"], StringComparison.Ordinal);

        // A plain successful re-run: the new key is active, the old one still routes (grace), the step error is cleared.
        await ActAsync(h, tenantId, "messaging-service", new { });
        var key2 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.NotEqual(key1, key2);
        Assert.Contains(key2, service.Fields["inbound_request_url"], StringComparison.Ordinal);
        Assert.Null((await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!.LastError);
        await using var preTenant = TenantScope.Create(Sql, null);
        foreach (var key in new[] { key0, key1, key2 })
            Assert.Equal(connection.Id, (await ProviderWebhookRouteService.ResolveAsync(preTenant, key, default))?.ConnectionId);
        Assert.Equal(1, await AdminScalarAsync(tenantId,
            "SELECT COUNT(*) FROM integration.ProviderWebhookRoute WHERE TenantId = @t AND ConnectionId = @c AND RetiredAt IS NULL", ("@t", tenantId), ("@c", connection.Id)));
    }

    [Fact]
    public async Task Reconciler_polls_only_its_steps_a_batch_at_a_time()
    {
        var (tenantId, _, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var group = await ActAsync(h, tenantId, "business-profile", Profile());
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        var rooftop = await ActAsync(h, tenantId, "business-profile", new { rooftopId = rooftopB });
        h.Twilio.CustomerProfiles[group.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        h.Twilio.CustomerProfiles[rooftop.GetProperty("providerRef").GetString()!].Status = "twilio-approved";

        // A batch of one: one step polled, the rest continue a minute later.
        await ReconcileAsync(h, tenantId, batchSize: 1);
        var states = new[] { (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.Status,
            (await StepAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.BusinessProfile))!.Status };
        Assert.Single(states, x => x == OnboardingStepStatus.Done);
        Assert.InRange((await ReconcileDueAsync(tenantId))!.Value - _api.Time.GetUtcNow().UtcDateTime, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
        await ReconcileAsync(h, tenantId, batchSize: 1);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.Status);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.BusinessProfile))!.Status);

        // A waiting step the reconciler does not poll (here a manual one) does not keep it scheduled, and is left alone.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<OnboardingWriteResult.Ok>(await h.Services.GetRequiredService<OnboardingService>().SetAsync(db, tenantId, OnboardingTrack.SmsBrand, null,
                OnboardingSteps.CarrierOptOut, OnboardingStepStatus.WaitingOnProvider, null, null, "test", default));
        await ReconcileAsync(h, tenantId);
        Assert.Null(await ReconcileDueAsync(tenantId));
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.CarrierOptOut))!.Status);
    }

    [Fact]
    public async Task Profile_without_address_and_untruthful_opt_in_are_refused()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(), HttpStatusCode.OK);
        // A document stored before the address was encrypted (no address in it): no usable profile, nothing blank is sent to Twilio (M1).
        var row = (await AdminQueryAsync(tenantId,
            "SELECT p.Id, p.OnboardingId FROM integration.MessagingBusinessProfile p WHERE p.TenantId = @t", ("@t", tenantId))).Single();
        var old = await h.Services.GetRequiredService<IFieldEncryptor>().EncryptAsync(tenantId, Purposes.MessagingOnboardingBusinessProfile, (Guid)row[1]!,
            JsonSerializer.Serialize(new { ein = EinDigits, contactFirstName = FirstName, contactLastName = LastName, contactEmail = ContactEmail, contactPhone = "+15550108812" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), default);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
            await Db.ExecAsync(admin, "UPDATE integration.MessagingBusinessProfile SET PiiEncrypted = @b, EncryptionKeyId = @k WHERE Id = @i",
                ("@b", old.Ciphertext), ("@k", old.KeyId), ("@i", (Guid)row[0]!));
        var calls = h.Fake.Requests.Count;
        var missing = await ActAsync(h, tenantId, "business-profile", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("onboarding-profile-missing", missing.GetProperty("reasonCode").GetString());
        Assert.Equal(calls, h.Fake.Requests.Count);

        // An operator's opt-in description must describe the third-party flow exactly when the override is effective (M2).
        var own = CampaignRegistrationText.Build(LegalName);
        var withThirdParty = CampaignRegistrationText.Build(LegalName, ["Fake Leads Co"]);
        var body = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples(), optInDescription = withThirdParty },
            HttpStatusCode.BadRequest);
        Assert.Contains("opt-in-must-not-describe-third-party", body.GetRawText(), StringComparison.Ordinal);
        await GrantAsync(tenantId, null, EntitlementKeys.SmsAllowThirdPartyLeadConsent, "true");
        body = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples(), optInDescription = own }, HttpStatusCode.BadRequest);
        Assert.Contains("opt-in-must-describe-third-party", body.GetRawText(), StringComparison.Ordinal);
        // The truthful one passes these checks (and stops at the next: the brand is not registered yet).
        await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples(), optInDescription = withThirdParty }, HttpStatusCode.Conflict, OutOfOrder);
    }

    [Fact]
    public async Task Promote_accepts_only_a_staged_key_within_the_grace()
    {
        var (tenantId, _, _) = await TenantAsync();
        var routes = _api.Services.GetRequiredService<ProviderWebhookRouteService>();
        var connections = _api.Services.GetRequiredService<ProviderConnectionService>();
        Guid connectionId;
        await using (var db = TenantScope.Create(Sql, tenantId))
            connectionId = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, tenantId, null, ProviderKind.Twilio, ProviderChannel.Sms, null, default)).ConnectionId;
        var active = (await routes.GetActiveKeyAsync(tenantId, connectionId, default))!;
        var activeId = (Guid)(await AdminScalarAsync(tenantId,
            "SELECT Id FROM integration.ProviderWebhookRoute WHERE TenantId = @t AND ConnectionId = @c AND RetiredAt IS NULL", ("@t", tenantId), ("@c", connectionId)))!;

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            // The active key is not staged: refused.
            Assert.Equal(50044, (await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.Twilio, activeId, default))).Number);

            // A staged key that aged past the grace: refused, and the active key stays.
            var (expiredId, _) = await routes.StageAsync(db, tenantId, connectionId, ProviderKind.Twilio, default);
            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
                await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(DAY, -8, SYSUTCDATETIME()) WHERE Id = @i", ("@i", expiredId));
            Assert.Equal(50044, (await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.Twilio, expiredId, default))).Number);
            Assert.Equal(active, await routes.GetActiveKeyAsync(tenantId, connectionId, default));

            // Another connection's staged key: refused.
            var otherId = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, tenantId, null, ProviderKind.Twilio, ProviderChannel.Sms, null, default)).ConnectionId;
            var (foreignId, _) = await routes.StageAsync(db, tenantId, otherId, ProviderKind.Twilio, default);
            Assert.Equal(50044, (await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.Twilio, foreignId, default))).Number);

            // Final fix wave (T12): the procedure clamps the grace to 90 days whatever the caller passes: a key staged 100 days ago is refused
            // even with a grace of 100000 hours.
            var (ancientId, _) = await routes.StageAsync(db, tenantId, connectionId, ProviderKind.Twilio, default);
            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
                await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(DAY, -100, SYSUTCDATETIME()) WHERE Id = @i", ("@i", ancientId));
            Assert.Equal(50044, (await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.Twilio, ancientId, default, TimeSpan.FromHours(100_000)))).Number);

            // A fresh staged key of the connection: promoted.
            var (stagedId, stagedKey) = await routes.StageAsync(db, tenantId, connectionId, ProviderKind.Twilio, default);
            await routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.Twilio, stagedId, default);
            Assert.Equal(stagedKey, await routes.GetActiveKeyAsync(tenantId, connectionId, default));
        }
    }

    [Fact]
    public async Task Staged_key_expired_before_promotion_is_recorded_not_a_500()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var provisioning = h.Services.GetRequiredService<TwilioProvisioning>();
        async Task AgeAsync(Guid stagedId)
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
            await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(DAY, -8, SYSUTCDATETIME()) WHERE Id = @i", ("@i", stagedId));
        }

        // First run (step not Done): the staged key ages past the grace before promotion → ActionRequired webhook-promote-failed, 409.
        await ActAsync(h, tenantId, "subaccount", new { });
        var profile = await ActAsync(h, tenantId, "business-profile", Profile());
        h.Twilio.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileAsync(h, tenantId);
        var brand = await ActAsync(h, tenantId, "brand", new { });
        h.Twilio.Brands[brand.GetProperty("providerRef").GetString()!].Status = "APPROVED";
        await ReconcileAsync(h, tenantId);
        var campaign = await ActAsync(h, tenantId, "campaign", new { useCase = "MIXED", sampleMessages = Samples() });
        h.Twilio.Campaigns[campaign.GetProperty("providerRef").GetString()!].Status = "VERIFIED";
        await ReconcileAsync(h, tenantId);
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var key0 = await routes.GetActiveKeyAsync(tenantId, connection.Id, default);
        provisioning.BeforePromote = AgeAsync;
        try
        {
            var first = await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            Assert.Equal("webhook-promote-failed", first.GetProperty("reasonCode").GetString());
            var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.ActionRequired, "webhook-promote-failed"), (step.Status, step.LastError));
            Assert.Equal(key0, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));

            // A re-run that works makes it Done.
            provisioning.BeforePromote = null;
            await ActAsync(h, tenantId, "messaging-service", new { });
            Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!.Status);
            var key1 = await routes.GetActiveKeyAsync(tenantId, connection.Id, default);

            // A re-run of the Done step that hits the same: stays Done, webhook-update-failed, the old key active, 409.
            provisioning.BeforePromote = AgeAsync;
            var rerun = await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            Assert.Equal("webhook-update-failed", rerun.GetProperty("reasonCode").GetString());
            step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.Done, "webhook-update-failed"), (step.Status, step.LastError));
            Assert.Equal(key1, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
        }
        finally
        {
            provisioning.BeforePromote = null;
        }
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error && e.Category.Contains("Twilio", StringComparison.Ordinal));
    }

    // ---- final fix wave -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Promote_failure_other_than_expiry_is_left_pending_then_promoted_by_reconciler_or_rerun()
    {
        // F6: Twilio has the staged key's URLs but the promotion failed (not 50044): pending, the step stays Done, the old key stays active;
        // the reconciler (or the next re-run, before it stages a new key) reads Twilio's URL back and promotes the staged key.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        var provisioning = h.Services.GetRequiredService<TwilioProvisioning>();
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        var service = Assert.Single(h.Twilio.Services.Values);
        var key0 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        try
        {
            provisioning.BeforePromote = _ => throw new InvalidOperationException("simulated promotion failure");
            var pending = await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            Assert.Equal(WebhookPromotion.PendingCode, pending.GetProperty("reasonCode").GetString());
            var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.Done, WebhookPromotion.PendingCode), (step.Status, step.LastError));
            Assert.NotNull(WebhookPromotion.Read(step.ConfigJson));
            Assert.Equal(key0, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
            Assert.DoesNotContain(key0, service.Fields["inbound_request_url"], StringComparison.Ordinal);
            Assert.NotNull(await ReconcileDueAsync(tenantId));
            // The key never reaches the step row (only its hash).
            Assert.DoesNotContain(service.Fields["inbound_request_url"].Split('/')[^2], step.ConfigJson!, StringComparison.Ordinal);

            // The reconciler finishes it: the key Twilio carries becomes the active one; the marker and the error are cleared.
            provisioning.BeforePromote = null;
            await ReconcileAsync(h, tenantId);
            var key1 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
            Assert.NotEqual(key0, key1);
            Assert.Contains(key1, service.Fields["inbound_request_url"], StringComparison.Ordinal);
            step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
            Assert.Null(WebhookPromotion.Read(step.ConfigJson));
            Assert.Null(await ReconcileDueAsync(tenantId));

            // Pending again; this time the operator's next re-run finishes it first, then rotates as usual.
            provisioning.BeforePromote = _ => throw new InvalidOperationException("simulated promotion failure");
            await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            var stagedUrl = service.Fields["inbound_request_url"];
            provisioning.BeforePromote = null;
            await ActAsync(h, tenantId, "messaging-service", new { });
            var key2 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
            Assert.Contains(key2, service.Fields["inbound_request_url"], StringComparison.Ordinal);
            Assert.DoesNotContain(key2, stagedUrl, StringComparison.Ordinal);
            step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
            Assert.Null(WebhookPromotion.Read(step.ConfigJson));
            Assert.Contains(_api.Logs.Entries, e => e.AllText.Contains("pending webhook key promotion finished: Promoted", StringComparison.Ordinal));
        }
        finally
        {
            provisioning.BeforePromote = null;
        }
    }

    [Fact]
    public async Task Reconciler_survives_a_failing_step_and_operator_calls_revive_it()
    {
        // F7: one step's exception neither ends the run nor the job; an operator's call on a waiting step reschedules a job that gave up.
        var (tenantId, _, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        var group = await ActAsync(h, tenantId, "business-profile", Profile());
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        var rooftop = await ActAsync(h, tenantId, "business-profile", new { rooftopId = rooftopB });
        var groupProfile = group.GetProperty("providerRef").GetString()!;
        h.Twilio.CustomerProfiles[rooftop.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        h.Twilio.Intercept = seen => seen.Method == HttpMethod.Get && seen.Uri.AbsolutePath == "/v1/CustomerProfiles/" + groupProfile
            ? throw new InvalidOperationException("simulated handler failure") : null;

        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.BusinessProfile))!.Status);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile))!.Status);
        Assert.InRange((await ReconcileDueAsync(tenantId))!.Value - _api.Time.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
        Assert.Contains(_api.Logs.Entries, e => e.AllText.Contains("could not be reconciled (InvalidOperationException)", StringComparison.Ordinal));
        h.Twilio.Intercept = null;

        // The job gave up (gone): the operator's call on the waiting step brings it back.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
            await Db.ExecAsync(admin, "DELETE platform.ScheduledJob WHERE TenantId = @t AND Kind = @k", ("@t", tenantId), ("@k", CrmEvents.OnboardingReconcileJob));
        Assert.Null(await ReconcileDueAsync(tenantId));
        Assert.Equal("WaitingOnProvider", (await ActAsync(h, tenantId, "business-profile", new { })).GetProperty("status").GetString());
        Assert.NotNull(await ReconcileDueAsync(tenantId));
    }

    /// <summary>
    /// Patch after re-review (I1): a promotion that committed although its commit was reported failed is recorded pending; the reconciler and
    /// the operator's re-run finish it (the key is already active) instead of failing on SQL 50044. A staged key that can no longer be promoted
    /// (aged past the grace in the database) clears the marker with webhook-promote-failed, never dooming the reconciler's run.
    /// </summary>
    [Fact]
    public async Task Promotion_that_committed_but_reported_failure_is_finished_not_failed()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await BrandUnitLiveAsync(h, tenantId);
        var provisioning = h.Services.GetRequiredService<TwilioProvisioning>();
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        var service = Assert.Single(h.Twilio.Services.Values);
        async Task CommittedThenThrowAsync(Guid stagedId)
        {
            await using (var db = TenantScope.Create(Sql, tenantId))
                await routes.PromoteAsync(db, tenantId, connection.Id, ProviderKind.Twilio, stagedId, default);
            throw new TimeoutException("simulated: the commit applied, its acknowledgement was lost");
        }
        async Task AssertFinishedAsync(string? lastError)
        {
            var step = (await StepAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService))!;
            Assert.Equal((OnboardingStepStatus.Done, lastError), (step.Status, step.LastError));
            Assert.Null(WebhookPromotion.Read(step.ConfigJson));
        }
        try
        {
            // The reconciler finishes it cleanly: the staged key is already the active one.
            provisioning.BeforePromote = CommittedThenThrowAsync;
            await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            provisioning.BeforePromote = null;
            var key1 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
            Assert.Contains(key1, service.Fields["inbound_request_url"], StringComparison.Ordinal);
            await ReconcileAsync(h, tenantId);
            await AssertFinishedAsync(null);
            Assert.Equal(key1, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
            Assert.Null(await ReconcileDueAsync(tenantId));

            // The operator's re-run finishes it too (2xx), then rotates as usual.
            provisioning.BeforePromote = CommittedThenThrowAsync;
            await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            provisioning.BeforePromote = null;
            Assert.Equal("Done", (await ActAsync(h, tenantId, "messaging-service", new { })).GetProperty("status").GetString());
            await AssertFinishedAsync(null);

            // A staged key that aged past the grace in the database (50044 if promoted): the reconciler's run completes, the marker is cleared
            // with webhook-promote-failed.
            provisioning.BeforePromote = async stagedId =>
            {
                await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
                    await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(DAY, -8, SYSUTCDATETIME()) WHERE Id = @i", ("@i", stagedId));
                throw new TimeoutException("simulated");
            };
            await ActAsync(h, tenantId, "messaging-service", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            provisioning.BeforePromote = null;
            await ReconcileAsync(h, tenantId);
            await AssertFinishedAsync(WebhookPromotion.ExpiredCode);
        }
        finally
        {
            provisioning.BeforePromote = null;
        }
    }

    /// <summary>
    /// Patch after re-review (N4): a run the time budget cut short books its next run the normal interval from the clock at the end of the run
    /// (never already due).
    /// </summary>
    [Fact]
    public async Task Reconciler_run_cut_by_its_budget_continues_after_the_interval_from_now()
    {
        var (tenantId, _, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subaccount", new { });
        await ActAsync(h, tenantId, "business-profile", Profile());
        await SendAsync(h, HttpMethod.Put, $"/ops/tenants/{tenantId}/onboarding/business-profile", Profile(rooftopB), HttpStatusCode.OK);
        await ActAsync(h, tenantId, "subaccount", new { rooftopId = rooftopB });
        await ActAsync(h, tenantId, "business-profile", new { rooftopId = rooftopB });
        var slow = 0;
        h.Twilio.Intercept = seen =>
        {
            // The first poll is slow: past the run budget.
            if (seen.Method == HttpMethod.Get && seen.Uri.AbsolutePath.StartsWith("/v1/CustomerProfiles/", StringComparison.Ordinal) && Interlocked.Increment(ref slow) == 1)
                _api.Time.Advance(OnboardingReconcilerJobHandler.RunBudget + TimeSpan.FromSeconds(1));
            return null;
        };
        await ReconcileAsync(h, tenantId);
        h.Twilio.Intercept = null;
        Assert.Equal(1, slow);
        var end = _api.Time.GetUtcNow().UtcDateTime;
        Assert.InRange((await ReconcileDueAsync(tenantId))!.Value - end, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
    }

    [Fact]
    public async Task Subaccount_lookup_reuses_only_an_active_subaccount()
    {
        // T8: a suspended (or closed) subaccount under our deterministic name is never adopted.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var suspended = h.Twilio.AddAccount(TwilioProvisioning.Name(tenantId, "sub"));
        suspended.Status = "suspended";
        await ActAsync(h, tenantId, "subaccount", new { });
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        Assert.NotEqual(suspended.Sid, SubaccountSid(connection));
        Assert.Equal(2, h.Twilio.AccountsNamed(TwilioProvisioning.Name(tenantId, "sub")).Count());
    }

    private static string TwilioTenantPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
