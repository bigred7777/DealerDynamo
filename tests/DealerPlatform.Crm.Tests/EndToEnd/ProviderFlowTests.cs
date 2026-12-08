using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using DealerPlatform.Workers;
using DealerPlatform.Workers.Handlers;
using DealerPlatform.Workers.Scheduling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using RabbitMQ.Client;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace DealerPlatform.Crm.Tests.EndToEnd;

/// <summary>
/// Plan 4 Task 15: real delivery end to end, in-process over this assembly's containers. The real API host (ops onboarding actions, the provider
/// webhooks, staff endpoints) and the real Workers host (<see cref="WorkersHost.CreateBuilder"/>: the outbox relay, the CRM consumers and
/// <c>SchedulerHost</c> claiming as dp_scheduler, running the onboarding reconciler, the process steps and the campaign batches). Twilio and SendGrid
/// are the stateful fakes (<see cref="FakeTwilio"/>, <see cref="FakeSendGrid"/>), put behind each host's own named provider HttpClients
/// (<see cref="FakeProviderClients"/>); no live call is made. Both hosts share the one fake of each provider, as both share the real ones.
/// <para>
/// Onboarding goes through the operator endpoints and the provider-side approvals the fakes model; each provider-waiting step is then advanced
/// by the Workers' own reconciler job (its 15-minute due time is brought forward, nothing else). Every flow ends by proving another tenant saw
/// nothing: it holds a customer with the same phone number or address, and neither its consent, its messages nor its onboarding change.
/// </para>
/// <para>
/// Quiet hours: the Workers run on the real clock, so each tenant's rooftop zone is chosen so that it is early afternoon there now, and the
/// customers' fictional 555 numbers map to no zone of their own (checked).
/// </para>
/// </summary>
[Collection("platform")]
public sealed class ProviderFlowTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly TimeSpan FlowTimeout = TimeSpan.FromSeconds(60);
    private static readonly string[] CrmQueues = ["dp.crm-leads", "dp.crm-messages", "dp.crm-system-sms", "dp.crm-email-suppression", "dp.crm-email-bounce-clear", "dp.realtime"];
    private const string Ip = "192.0.2.10";
    private const string LegalName = "Fakeflow Motors Group LLC";

    private readonly ApiFactory _api = new(platform);
    private readonly CapturingLoggerProvider _workerLogs = new();
    private readonly List<IHost> _hosts = [];
    private readonly FakeTwilio _twilio = new() { Provisioning = new FakeTwilioProvisioning() };
    private readonly FakeDnsZone _zone = new();
    private readonly FakeSendGrid _sendGrid = new() { Provisioning = new FakeSendGridProvisioning() };
    private readonly FakeDmarcChecker _dmarc = new();
    private WebApplicationFactory<ApiEntryPoint>? _app;
    private Operator? _operator;

    private SqlServerFixture Sql => platform.Sql;

    private FakeTwilioProvisioning TwilioState => _twilio.Provisioning!;

    private FakeSendGridProvisioning SendGridState => _sendGrid.Provisioning!;

    /// <summary>The fakes answer every send with a fresh provider id (callbacks match on it), as the real providers do.</summary>
    public Task InitializeAsync()
    {
        SendGridState.Zone = _zone;
        _twilio.Respond = _ => FakeTwilio.Json(HttpStatusCode.Created, FakeTwilio.MessageCreated(Sid("SM"), segments: 1));
        _sendGrid.Respond = seen => seen.Method == HttpMethod.Post ? FakeSendGrid.Accepted("fakexid" + Guid.NewGuid().ToString("N")) : new HttpResponseMessage(HttpStatusCode.NoContent);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- hosts

    private WebApplicationFactory<ApiEntryPoint> App => _app ??= _api.WithWebHostBuilder(b =>
    {
        b.UseSetting(MessagingProviders.TwilioParentAccountSidKey, FakeTwilioProvisioning.ParentSid);
        b.UseSetting(MessagingProviders.TwilioParentAuthTokenKey, FakeTwilioProvisioning.ParentToken);
        b.UseSetting(MessagingProviders.SendGridIpsKey + ":0", Ip);
        b.UseSetting(MessagingProviders.EmailSharedParentDomainKey, FakeDnsZone.DefaultZone);
        // The real adapters (the test environment otherwise forces the logging providers).
        b.UseSetting(MessagingProviderOptions.ForceLoggingKey, "false");
        b.ConfigureTestServices(s =>
        {
            s.UseFakeProviders(_twilio, _sendGrid);
            s.AddSingleton<IDmarcChecker>(_dmarc);
            s.AddSingleton<IDnsZoneClient>(_zone);
        });
    });

    /// <summary>The Workers host as deployed (Production: no environment set), on this assembly's containers and the API's Redis environment.</summary>
    private IHost BuildWorkers()
    {
        var builder = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = ApiFactory.UnsubscribePublicBaseUrl,
            ["ConnectionStrings:App"] = Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = Sql.SchedulerConnectionString,
            ["ConnectionStrings:KillSwitch"] = Sql.KillSwitchConnectionString,
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["RabbitMq:ClientName"] = "provider-e2e-" + Guid.NewGuid().ToString("N")[..8],
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = _api.RedisEnvironment,
            ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["OutboxRelay:PollInterval"] = "00:00:00.200",
            ["Scheduler:PollInterval"] = "00:00:00.200",
            // The run's test KEK, as the API's (the Workers decrypt the connection secrets the API stored). Outside Development the local KEK
            // must be allowed explicitly.
            [KeyEncryptionSetup.ProviderKey] = KeyEncryptionSetup.LocalProvider,
            [LocalKeyEncryptionKeyProvider.AllowLocalKekKey] = "true",
            [LocalKeyEncryptionKeyProvider.ConfigurationKey] = IdentityTestHost.Kek,
            // The platform settings a real provider needs (Twilio callback URLs, the SendGrid parent key), as the API's.
            [MessagingProviders.WebhooksPublicBaseUrlKey] = ApiFactory.WebhooksPublicBaseUrl,
            [MessagingProviders.SendGridParentApiKeyKey] = ApiFactory.SendGridParentApiKey,
            [MessagingProviderOptions.ForceLoggingKey] = "false",
        });
        builder.Logging.AddProvider(_workerLogs);
        builder.Services.UseFakeProviders(_twilio, _sendGrid);
        var host = builder.Build();
        _hosts.Add(host);
        return host;
    }

    private async Task<IHost> StartWorkersAsync()
    {
        var host = BuildWorkers();
        await host.StartAsync();
        await WaitForConsumersAsync(minimum: 1);
        await DrainAsync();
        return host;
    }

    private async Task<TimeSpan> StopWorkersAsync(IHost host)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await host.StopAsync(stop.Token);
            return clock.Elapsed;
        }
        finally
        {
            _hosts.Remove(host);
            host.Dispose();
        }
    }

    public async Task DisposeAsync()
    {
        var failures = new List<Exception>();
        foreach (var host in _hosts.ToList())
        {
            try
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await host.StopAsync(stop.Token);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
            finally
            {
                try { host.Dispose(); } catch (Exception e) { failures.Add(e); }
            }
        }

        _hosts.Clear();
        try
        {
            if (_app is not null)
                await _app.DisposeAsync();
            await _api.DisposeAsync();
        }
        catch (Exception e)
        {
            failures.Add(e);
        }

        if (failures.Count > 0)
            throw new AggregateException("Disposing the end-to-end hosts failed.", failures);
    }

    private async Task<Dictionary<string, (uint Messages, uint Consumers)>> QueuesAsync()
    {
        var factory = new ConnectionFactory { Uri = new Uri(platform.Rabbit.AmqpUri) };
        await using var connection = await factory.CreateConnectionAsync();
        var result = new Dictionary<string, (uint, uint)>();
        foreach (var queue in CrmQueues)
        {
            try
            {
                await using var channel = await connection.CreateChannelAsync();
                var ok = await channel.QueueDeclarePassiveAsync(queue);
                result[queue] = (ok.MessageCount, ok.ConsumerCount);
            }
            catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
            {
                result[queue] = (0, 0);
            }
        }

        return result;
    }

    private async Task WaitForConsumersAsync(uint minimum = 0, uint? exactly = null)
    {
        var last = new Dictionary<string, (uint Messages, uint Consumers)>();
        await WaitUntilAsync(async () =>
        {
            last = await QueuesAsync();
            return last.Values.All(q => exactly is { } n ? q.Consumers == n : q.Consumers >= minimum);
        }, TimeSpan.FromSeconds(15), () => "consumers: " + string.Join(", ", last.Select(q => $"{q.Key}={q.Value.Consumers}")));
    }

    /// <summary>No undispatched outbox row and no ready message on a CRM queue, twice in a row (other tests' leftovers included).</summary>
    private async Task DrainAsync()
    {
        var quiet = 0;
        var undispatched = 0;
        var last = new Dictionary<string, (uint Messages, uint Consumers)>();
        await WaitUntilAsync(async () =>
        {
            undispatched = (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT COUNT(*) FROM platform.OutboxMessage WHERE DispatchedAt IS NULL AND PoisonedAt IS NULL"))!;
            last = await QueuesAsync();
            quiet = undispatched == 0 && last.Values.All(q => q.Messages == 0) ? quiet + 1 : 0;
            return quiet >= 2;
        }, FlowTimeout, () => $"backlog: {undispatched} undispatched; " + string.Join(", ", last.Select(q => $"{q.Key}={q.Value.Messages}")));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<string> describe)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            if (deadline.Elapsed > timeout)
                throw new TimeoutException($"Not reached within {timeout}: {describe()}");
            await Task.Delay(100);
        }
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> read, TimeSpan timeout, string what) where T : class
    {
        T? value = null;
        await WaitUntilAsync(async () => (value = await read()) is not null, timeout, () => what);
        return value!;
    }

    private List<CapturedLog> WorkerErrors(Guid tenantId) =>
        [.. _workerLogs.Entries.Where(e => e.Level >= LogLevel.Error && Equals(e.Scope("TenantId"), tenantId))];

    private string ApiErrors() => string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 2000)]));

    // ---------------------------------------------------------------- data

    /// <summary>
    /// An <c>Etc/GMT</c> zone where it is 13:00 now (the Workers use the real clock): the 08:00-21:00 window is open for the whole test and a
    /// text's ValidityPeriod is hours.
    /// </summary>
    private static string AfternoonZone()
    {
        var offset = 13 - DateTime.UtcNow.Hour;
        if (offset < -12) offset += 24;
        if (offset > 14) offset -= 24;
        var id = offset == 0 ? "Etc/UTC" : $"Etc/GMT{(offset > 0 ? "-" : "+")}{Math.Abs(offset).ToString(CultureInfo.InvariantCulture)}";
        Assert.NotNull(TimeZoneInfo.FindSystemTimeZoneById(id));
        return id;
    }

    /// <summary>A fictional 555 number whose quiet hours are the rooftop zone's alone (checked, so the zone choice holds).</summary>
    private static string Phone(string zone)
    {
        var phone = "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);
        var zones = QuietHours.CandidateZones(phone, TimeZoneInfo.FindSystemTimeZoneById(zone));
        Assert.True(zones.Count == 1, $"the fictional number maps to zones of its own: {string.Join(", ", zones.Select(z => z.Id))}");
        return phone;
    }

    private static string Sid(string prefix) => prefix + "test" + Guid.NewGuid().ToString("N");

    private async Task<(Guid TenantId, Guid RooftopId, string Zone)> TenantAsync(string prefix)
    {
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(Sql, prefix + " " + Guid.NewGuid().ToString("N")[..8]);
        var zone = AfternoonZone();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = zone });
        await db.SaveChangesAsync();
        return (tenantId, rooftopId, zone);
    }

    private async Task<Operator> OperatorAsync() => _operator ??= await OperatorSignIn.CreateAsync(App.Services, () => App.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
    }), _api.Time);

    private HttpClient Public() => App.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private async Task<JsonElement> OpsAsync(HttpMethod method, string path, object? body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var op = await OperatorAsync();
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        var response = await op.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}\n{ApiErrors()}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private Task<JsonElement> SmsActAsync(Guid tenantId, string action, object body) =>
        OpsAsync(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms/{action}", body);

    private Task<JsonElement> EmailActAsync(Guid tenantId, string action, object body) =>
        OpsAsync(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/{action}", body);

    private async Task<MessagingOnboarding?> StepAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
    }

    /// <summary>Brings the tenant's pending reconciler job forward to now and waits until the Workers' scheduler has moved the step to Done.</summary>
    private async Task ReconcileUntilDoneAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step)
    {
        var moved = await Db.ExecAsync(Sql.AdminConnectionString, """
            UPDATE platform.ScheduledJob SET DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE TenantId = @t AND Kind = @k AND CompletedAt IS NULL AND FailedAt IS NULL
            """, ("@t", tenantId), ("@k", CrmEvents.OnboardingReconcileJob));
        Assert.True(moved == 1, $"expected the tenant's pending reconciler job, found {moved}");
        MessagingOnboarding? row = null;
        await WaitUntilAsync(async () => (row = await StepAsync(tenantId, track, rooftopId, step))?.Status == OnboardingStepStatus.Done, FlowTimeout,
            () => $"{track}/{step} Done (is {row?.Status} {row?.LastError})");
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<DealerPlatform.Data.PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private async Task ConsentAsync(Guid tenantId, Guid customerId, ContactChannel channel, string point, ConsentBasis basis)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = channel, ContactPoint = point, Status = ConsentStatus.OptIn, Source = "web-form",
            CapturedAt = DateTime.UtcNow.AddDays(-1), Basis = basis, EvidenceRef = "form:" + Guid.NewGuid(), CapturedBy = ConsentCapturedBy.Dealer,
        });
        await db.SaveChangesAsync();
    }

    private Task<ContactConsent?> LatestConsentAsync(Guid tenantId, ContactChannel channel, string point) => ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking()
        .Where(c => c.Channel == channel && c.ContactPoint == point).OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.CreatedAt).FirstOrDefaultAsync());

    private Task<DeliveryStatus?> DeliveryAsync(Guid tenantId, Guid messageId) =>
        ReadAsync(tenantId, db => db.Set<Message>().Where(m => m.Id == messageId).Select(m => (DeliveryStatus?)m.DeliveryStatus).SingleOrDefaultAsync());

    private Task WaitForDeliveryAsync(Guid tenantId, Guid messageId, DeliveryStatus status) =>
        WaitUntilAsync(async () => await DeliveryAsync(tenantId, messageId) == status, FlowTimeout, () => $"message {messageId} {status}");

    /// <summary>
    /// The other tenant: a customer with the same phone number (and address) and a written, dealer-captured opt-in for both. The flows must leave
    /// its consent, messages and onboarding exactly as they were.
    /// </summary>
    private async Task<(Guid TenantId, Guid CustomerId)> OtherTenantAsync(string? phone = null, string? email = null)
    {
        var (tenantId, _, _) = await TenantAsync("E2E Other");
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Other", "Tenant", emails: email is null ? null : [email], phones: phone is null ? null : [phone]);
        if (phone is not null)
            await ConsentAsync(tenantId, customerId, ContactChannel.Sms, phone, ConsentBasis.Written);
        if (email is not null)
            await ConsentAsync(tenantId, customerId, ContactChannel.Email, email, ConsentBasis.Written);
        return (tenantId, customerId);
    }

    private async Task AssertOtherTenantSawNothingAsync(Guid otherTenantId, string? phone, string? email)
    {
        if (phone is not null)
            Assert.Equal(ConsentStatus.OptIn, (await LatestConsentAsync(otherTenantId, ContactChannel.Sms, phone))!.Status);
        if (email is not null)
            Assert.Equal(ConsentStatus.OptIn, (await LatestConsentAsync(otherTenantId, ContactChannel.Email, email))!.Status);
        Assert.Equal(0, await ReadAsync(otherTenantId, db => db.Set<Message>().CountAsync()));
        Assert.Equal(0, await ReadAsync(otherTenantId, db => db.Set<MessagingOnboarding>().CountAsync()));
        Assert.Equal(0, await ReadAsync(otherTenantId, db => db.Set<ProviderConnection>().CountAsync()));
        Assert.Equal(0, await ReadAsync(otherTenantId, db => db.Set<InboundFailure>().CountAsync()));
        Assert.Empty(WorkerErrors(otherTenantId));
    }

    // ---------------------------------------------------------------- Twilio

    private sealed record SmsLive(string Number, string AuthToken, string InboundPath, string Zone);

    private static object Profile() => new
    {
        legalName = LegalName,
        ein = "00-0071299",
        address = new { street = "88 Nowhereflow Lane", city = "Fakeburgton", state = "OH", postalCode = "43002" },
        contact = new { firstName = "Flowa", lastName = "Fakewhistle", email = "flow.contact.0042@example.test", phone = "(555) 010-0042" },
        website = "https://fakeflow.example.test",
    };

    /// <summary>A signed Twilio callback: X-Twilio-Signature over the public URL Twilio was given and the sorted form, with the subaccount's token.</summary>
    private async Task<HttpResponseMessage> PostTwilioAsync(string pathAndQuery, string authToken, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, pathAndQuery) { Content = new FormUrlEncodedContent(form) };
        request.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, TwilioSignature.Compute(authToken, ApiFactory.WebhooksPublicBaseUrl + pathAndQuery, form));
        return await Public().SendAsync(request);
    }

    /// <summary>Twilio's <c>delivered</c> status callback for a send the fake recorded (to the StatusCallback URL that send carried).</summary>
    private async Task DeliveredAsync(FakeTwilio.Seen send, string authToken, string sid)
    {
        // Twilio leaves the fragment (its connection overrides, F2) out of the request it sends, and so out of the signed URL.
        var callback = TwilioSmsProvider.WithoutFragment(send.Form["StatusCallback"]);
        Assert.EndsWith(TwilioSmsProvider.ConnectionOverrides, send.Form["StatusCallback"], StringComparison.Ordinal);
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/", callback, StringComparison.Ordinal);
        var response = await PostTwilioAsync(callback[ApiFactory.WebhooksPublicBaseUrl.Length..], authToken, new Dictionary<string, string>
        {
            ["AccountSid"] = "ACtest" + new string('0', 26), ["MessageSid"] = sid, ["MessageStatus"] = "delivered", ["From"] = send.Form["From"], ["To"] = send.Form["To"],
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<FakeTwilio.Seen> TwilioSendAsync(Func<FakeTwilio.Seen, bool> match, string what) => WaitForAsync(() => Task.FromResult(_twilio.Requests.FirstOrDefault(r =>
        r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/Messages.json", StringComparison.Ordinal) && match(r))), FlowTimeout, what);

    /// <summary>
    /// The SMS track from nothing to Live through the operator endpoints, with the Workers running: subaccount, Trust Hub profile, brand and campaign
    /// (approved at the fake, each advanced by the Workers' reconciler job), messaging service, the rooftop's number, the carrier opt-out
    /// confirmation, then the test text: queued by the API, sent by the Workers through Twilio, delivered by Twilio's signed status callback, and
    /// completed by the reconciler. The operator then marks the rooftop live.
    /// </summary>
    private async Task<SmsLive> OnboardSmsAsync(Guid tenantId, Guid rooftopId, string zone)
    {
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Sms); // sms.included (and SmsBrand rows, removed: provisioned for real)
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            await db.SaveChangesAsync();
        }

        await SmsActAsync(tenantId, "subaccount", new { });
        var profile = await SmsActAsync(tenantId, "business-profile", Profile());
        Assert.Equal("WaitingOnProvider", profile.GetProperty("status").GetString());
        TwilioState.CustomerProfiles[profile.GetProperty("providerRef").GetString()!].Status = "twilio-approved";
        await ReconcileUntilDoneAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile);

        var brand = await SmsActAsync(tenantId, "brand", new { });
        TwilioState.Brands[brand.GetProperty("providerRef").GetString()!].Status = "APPROVED";
        await ReconcileUntilDoneAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand);

        var campaign = await SmsActAsync(tenantId, "campaign", new
        {
            useCase = "MIXED",
            sampleMessages = new[] { $"{LegalName}: your vehicle is ready for pickup. Reply STOP to opt out.", $"{LegalName}: thanks for your inquiry. Reply STOP to opt out." },
        });
        TwilioState.Campaigns[campaign.GetProperty("providerRef").GetString()!].Status = "VERIFIED";
        await ReconcileUntilDoneAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign);
        Assert.Equal("Done", (await SmsActAsync(tenantId, "messaging-service", new { })).GetProperty("status").GetString());

        var number = Phone(zone);
        TwilioState.Available.Add(number);
        Assert.Equal("Done", (await SmsActAsync(tenantId, "number", new { rooftopId })).GetProperty("status").GetString());
        await OpsAsync(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms-brand/carrier-optout", new { status = "Done", reason = "Opt-out handling verified" });

        // The test text, to a customer with a (transactional) opt-in.
        var to = Phone(zone);
        var testCustomer = await CrmTestData.CustomerAsync(Sql, tenantId, "Test", "Recipient", phones: [to]);
        await ConsentAsync(tenantId, testCustomer, ContactChannel.Sms, to, ConsentBasis.Verbal);
        var messageId = (await SmsActAsync(tenantId, "test-send", new { rooftopId, to })).GetProperty("messageId").GetGuid();
        var send = await TwilioSendAsync(r => r.Form.GetValueOrDefault("To") == to, "the onboarding test text at Twilio");
        Assert.Equal(number, send.Form["From"]);
        await WaitForDeliveryAsync(tenantId, messageId, DeliveryStatus.Sent);

        var connection = Assert.Single(await ReadAsync(tenantId, db => db.Set<ProviderConnection>().AsNoTracking().ToListAsync()));
        var token = TwilioState.Accounts[TwilioProvisioning.ConfigValue(connection, "subaccountSid")!].Fields["auth_token"];
        var sid = await ReadAsync(tenantId, db => db.Set<Message>().Where(m => m.Id == messageId).Select(m => m.ProviderMessageId).SingleAsync());
        await DeliveredAsync(send, token, sid!);
        await WaitForDeliveryAsync(tenantId, messageId, DeliveryStatus.Delivered);
        await ReconcileUntilDoneAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopId, OnboardingSteps.TestSend);
        await OpsAsync(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/sms-rooftop/live", new { rooftopId, status = "Done", reason = "Test text delivered" });

        var account = TwilioProvisioning.ConfigValue(connection, "subaccountSid");
        var service = Assert.Single(TwilioState.Services.Values, s => s.Account == account);
        Assert.EndsWith(TwilioSmsProvider.ConnectionOverrides, service.Fields["InboundRequestUrl"], StringComparison.Ordinal);
        var inbound = TwilioSmsProvider.WithoutFragment(service.Fields["InboundRequestUrl"]);
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/twilio/", inbound, StringComparison.Ordinal);
        return new SmsLive(number, token, inbound[ApiFactory.WebhooksPublicBaseUrl.Length..], zone);
    }

    /// <summary>A round-robin rule, the fallback process with one automated SMS step due at once, and the rooftop's ADF token.</summary>
    private async Task<(string AdfToken, string Marker)> CadenceAsync(Guid tenantId, Guid rooftopId)
    {
        var marker = "cadence-" + Guid.NewGuid().ToString("N")[..12];
        var userId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new User { Id = userId, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = "Rep", Status = UserStatus.Active });
            var template = new MessageTemplate { TenantId = tenantId, Name = "Auto " + marker, Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}} " + marker };
            db.Add(template);
            var process = new SalesProcess { TenantId = tenantId, Name = "E2E " + marker[..14] };
            db.Add(process);
            db.Add(new SalesProcessStep
            {
                TenantId = tenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Sms, OffsetMinutes = 0, AutoSend = true, MessageTemplateId = template.Id,
            });
            var team = new Team { TenantId = tenantId, Name = "Sales " + marker[..14], RooftopId = rooftopId };
            db.Add(team);
            db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = userId });
            db.Add(new LeadRoutingRule { TenantId = tenantId, RooftopId = rooftopId, Priority = 1, TeamId = team.Id, IsActive = true });
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, tenantId, userId, ["lead.write"], rooftopId);
        var token = Guid.NewGuid().ToString("N");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Webhook", token, "leads");
        return (token, marker);
    }

    private async Task<Guid> PostLeadAsync(Guid tenantId, Guid customerId, string token, string phone)
    {
        var adf = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <adf><prospect>
            <requestdate>{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</requestdate>
            <vehicle interest="buy" status="new"><year>2026</year><make>Hondo</make><model>Civix</model></vehicle>
            <customer><contact><name part="first">Pat</name><name part="last">Zebulon</name><phone type="voice">{phone}</phone></contact></customer>
            <provider><name>AutoTrader</name></provider>
            </prospect></adf>
            """;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/intake/adf/{token}") { Content = new StringContent(adf, Encoding.UTF8, "application/xml") };
        var response = await Public().SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"ADF post: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Guid? leadId = null;
        await WaitUntilAsync(async () => (leadId = await ReadAsync(tenantId, db =>
            db.Set<Lead>().Where(l => l.CustomerId == customerId).OrderByDescending(l => l.CreatedAt).Select(l => (Guid?)l.Id).FirstOrDefaultAsync())) is not null,
            FlowTimeout, () => "the lead");
        return leadId!.Value;
    }

    // ---------------------------------------------------------------- tests

    /// <summary>
    /// Onboarding through the operator endpoints and the Workers' reconciler, then a cadence SMS: an ADF lead enrolls in a process whose automated
    /// SMS step the real scheduler runs; the Workers send it through Twilio (the rooftop's number, the route-keyed status callback, a ValidityPeriod);
    /// Twilio's signed <c>delivered</c> callback marks it Delivered. Another tenant sees nothing.
    /// </summary>
    [Fact]
    public async Task Onboard_then_send_sms_end_to_end()
    {
        var (tenantId, rooftopId, zone) = await TenantAsync("E2E Twilio");
        var phone = Phone(zone);
        var (otherTenantId, _) = await OtherTenantAsync(phone: phone);
        await StartWorkersAsync();
        var live = await OnboardSmsAsync(tenantId, rooftopId, zone);

        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", phones: [phone]);
        await ConsentAsync(tenantId, customerId, ContactChannel.Sms, phone, ConsentBasis.Written);
        var (token, marker) = await CadenceAsync(tenantId, rooftopId);
        var leadId = await PostLeadAsync(tenantId, customerId, token, phone);

        var send = await TwilioSendAsync(r => r.Form.GetValueOrDefault("Body", "").Contains(marker, StringComparison.Ordinal), "the cadence text at Twilio");
        Assert.Equal((live.Number, phone), (send.Form["From"], send.Form["To"]));
        Assert.True(int.Parse(send.Form["ValidityPeriod"], CultureInfo.InvariantCulture) is >= 60 and <= TwilioSmsProvider.MaxValidityPeriodSeconds);
        var message = await WaitForAsync(() => ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.LeadId == leadId && m.Direction == Direction.Outbound && m.ProviderMessageId != null)), FlowTimeout, "the cadence message sent");
        Assert.Contains(message.Id.ToString("N"), send.Form["StatusCallback"], StringComparison.Ordinal);

        await DeliveredAsync(send, live.AuthToken, message.ProviderMessageId!);
        await WaitForDeliveryAsync(tenantId, message.Id, DeliveryStatus.Delivered);
        Assert.Single(_twilio.Requests, r => r.Method == HttpMethod.Post && r.Form.GetValueOrDefault("Body", "").Contains(marker, StringComparison.Ordinal));
        Assert.True(await ReadAsync(tenantId, db => db.Set<MessageUsage>().AnyAsync(u => u.RooftopId == rooftopId && u.Units > 0)), "usage metered");

        await AssertOtherTenantSawNothingAsync(otherTenantId, phone, null);
        Assert.Empty(WorkerErrors(tenantId));
    }

    /// <summary>
    /// STOP texted to the rooftop's Twilio number reaches the CRM through Twilio's signed inbound webhook: the consent is OptOut, the CRM's own
    /// confirmation goes out through Twilio, and the next automated SMS (a new lead's cadence step, run by the real scheduler) is refused by
    /// the consent gate: nothing else reaches Twilio for that number. Another tenant's customer with the same number keeps its opt-in.
    /// </summary>
    [Fact]
    public async Task Inbound_stop_via_twilio_blocks_next_auto_sms_end_to_end()
    {
        var (tenantId, rooftopId, zone) = await TenantAsync("E2E Stop");
        var phone = Phone(zone);
        var (otherTenantId, _) = await OtherTenantAsync(phone: phone);
        await StartWorkersAsync();
        var live = await OnboardSmsAsync(tenantId, rooftopId, zone);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", phones: [phone]);
        await ConsentAsync(tenantId, customerId, ContactChannel.Sms, phone, ConsentBasis.Written);
        var (token, marker) = await CadenceAsync(tenantId, rooftopId);

        var stop = await PostTwilioAsync(live.InboundPath, live.AuthToken, new Dictionary<string, string>
        {
            ["AccountSid"] = "ACtest" + new string('0', 26), ["MessageSid"] = Sid("SM"), ["From"] = phone, ["To"] = live.Number, ["Body"] = "Stop", ["NumSegments"] = "1",
        });
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal(ProviderWebhookEndpoints.EmptyTwiml, await stop.Content.ReadAsStringAsync());
        Assert.Equal(ConsentStatus.OptOut, (await LatestConsentAsync(tenantId, ContactChannel.Sms, phone))!.Status);
        var confirmation = await TwilioSendAsync(r => r.Form.GetValueOrDefault("To") == phone, "the opt-out confirmation at Twilio");
        Assert.Equal(live.Number, confirmation.Form["From"]);

        var leadId = await PostLeadAsync(tenantId, customerId, token, phone);
        var skipped = await WaitForAsync(() => ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.LeadId == leadId && a.Outcome == ProcessStepJobHandler.SkippedOutcome)), FlowTimeout, "the skipped step note");
        Assert.Contains(ConsentPolicy.SmsNoOptIn, skipped.Body, StringComparison.Ordinal);
        Assert.Empty(await ReadAsync(tenantId, db => db.Set<Message>().Where(m => m.LeadId == leadId && m.Direction == Direction.Outbound).ToListAsync()));
        Assert.DoesNotContain(_twilio.Requests, r => r.Form.GetValueOrDefault("Body", "").Contains(marker, StringComparison.Ordinal));
        Assert.Single(_twilio.Requests, r => r.Method == HttpMethod.Post && r.Form.GetValueOrDefault("To") == phone);

        await AssertOtherTenantSawNothingAsync(otherTenantId, phone, null);
        Assert.Empty(WorkerErrors(tenantId));
    }

    // ---------------------------------------------------------------- SendGrid

    /// <summary>A signed SendGrid event batch to the subuser's event webhook URL (the route key SendGrid was given), signed now.</summary>
    private async Task<HttpResponseMessage> PostSendGridEventsAsync(object[] events)
    {
        var hook = Assert.Single(SendGridState.Webhooks.Values);
        Assert.StartsWith(ApiFactory.WebhooksPublicBaseUrl + "/webhooks/sendgrid/", hook.Url, StringComparison.Ordinal);
        var body = JsonSerializer.SerializeToUtf8Bytes(events);
        var timestamp = FakeSendGrid.Timestamp(_api.Time.GetUtcNow());
        using var request = new HttpRequestMessage(HttpMethod.Post, hook.Url![ApiFactory.WebhooksPublicBaseUrl.Length..]) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation(SendGridSignature.SignatureHeader, FakeSendGrid.Sign(hook.Key!, timestamp, body));
        request.Headers.TryAddWithoutValidation(SendGridSignature.TimestampHeader, timestamp);
        return await Public().SendAsync(request);
    }

    private static object Event(string kind, string email, string providerId, Guid messageId) => new Dictionary<string, object>
    {
        ["email"] = email, ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["event"] = kind, ["sg_event_id"] = "evt" + Guid.NewGuid().ToString("N"),
        ["sg_message_id"] = providerId + ".filterdrecv-fake-0001", [SendGridEventTranslator.MessageIdArg] = messageId.ToString("N"),
    };

    private Task<FakeSendGrid.Seen> SendGridMailAsync(string to, string what) => WaitForAsync(() => Task.FromResult(_sendGrid.Requests.FirstOrDefault(r =>
        r.Method == HttpMethod.Post && r.Uri.AbsolutePath == SendGridClient.MailSendPath && r.Body.Contains(to, StringComparison.Ordinal))), FlowTimeout, what);

    /// <summary>
    /// The email track to Live with the Workers running: subuser and subdomain (the CNAMEs in the fake zone, the signed event webhook on the
    /// connection's route key), then the test email: queued by the API, sent by the Workers through SendGrid, delivered by SendGrid's signed event,
    /// completed by the reconciler; the operator marks the group live.
    /// </summary>
    private async Task OnboardEmailAsync(Guid tenantId, Guid rooftopId)
    {
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = rooftopId, Key = CampaignSendJobHandler.PostalAddressKey, Value = "1 Fake Street, Faketown, OH 43002" });
            await db.SaveChangesAsync();
        }

        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Email", $"crm-{Guid.NewGuid():N}@inbound.dealer.example", "crm");
        await EmailActAsync(tenantId, "subuser", new { });
        Assert.Equal("Done", (await EmailActAsync(tenantId, "subdomain", new { })).GetProperty("status").GetString());

        var to = $"test-{Guid.NewGuid():N}@example.com";
        await CrmTestData.CustomerAsync(Sql, tenantId, "Test", "Recipient", emails: [to]);
        var messageId = (await EmailActAsync(tenantId, "test-send", new { rooftopId, to })).GetProperty("messageId").GetGuid();
        await SendGridMailAsync(to, "the onboarding test email at SendGrid");
        await WaitForDeliveryAsync(tenantId, messageId, DeliveryStatus.Sent);
        var providerId = await ReadAsync(tenantId, db => db.Set<Message>().Where(m => m.Id == messageId).Select(m => m.ProviderMessageId).SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await PostSendGridEventsAsync([Event("delivered", to, providerId!, messageId)])).StatusCode);
        await WaitForDeliveryAsync(tenantId, messageId, DeliveryStatus.Delivered);
        await ReconcileUntilDoneAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend);
        await OpsAsync(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email-group/live", new { status = "Done", reason = "Test email delivered" });
    }

    /// <summary>
    /// A marketing email campaign scheduled through the staff API: the Workers' scheduler runs the batch and the Workers send it through SendGrid
    /// (the subuser's key, From the tenant's subdomain, the one-click unsubscribe headers); SendGrid's signed <c>unsubscribe</c> event then records
    /// the email OptOut (source <c>provider-unsubscribe</c>). Another tenant's customer with the same address keeps its opt-in.
    /// </summary>
    [Fact]
    public async Task Campaign_email_via_sendgrid_with_unsubscribe_end_to_end()
    {
        var (tenantId, rooftopId, _) = await TenantAsync("E2E SendGrid");
        var email = $"pat-{Guid.NewGuid():N}@customer.example";
        var (otherTenantId, _) = await OtherTenantAsync(email: email);
        await StartWorkersAsync();
        await OnboardEmailAsync(tenantId, rooftopId);

        await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", emails: [email]);
        var marker = "spring-" + Guid.NewGuid().ToString("N")[..10];
        Guid templateId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var template = new MessageTemplate { TenantId = tenantId, Name = "Spring " + marker, Channel = ContactChannel.Email, Subject = "Spring deals", Body = $"<p>Hi {{{{customer.firstName}}}}, {marker}</p>" };
            db.Add(template);
            await db.SaveChangesAsync();
            templateId = template.Id;
        }

        var user = await TestSignIn.CreateAsync(Sql, () => App.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, ["campaign.manage"], rooftopId);
        var created = await user.Client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Spring", type = "EquityMining", rooftopId, messageTemplateId = templateId,
            segmentDefinition = JsonDocument.Parse("""{"all":[{"field":"hasEmail","op":"eq","value":true}]}""").RootElement,
        });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var campaignId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        using (var schedule = new HttpRequestMessage(HttpMethod.Post, $"/api/campaigns/{campaignId}/schedule") { Content = JsonContent.Create(new { scheduledAt = DateTime.UtcNow.AddMinutes(-1) }) })
        {
            schedule.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag!.Tag);
            var scheduled = await user.Client.SendAsync(schedule);
            Assert.True(scheduled.StatusCode == HttpStatusCode.NoContent, await scheduled.Content.ReadAsStringAsync());
        }

        var send = await SendGridMailAsync(email, "the campaign email at SendGrid");
        var mail = JsonDocument.Parse(send.Body).RootElement;
        Assert.Equal("Bearer " + Assert.Single(SendGridState.ApiKeys.Values).Secret, send.Authorization);
        Assert.EndsWith("." + FakeDnsZone.DefaultZone, mail.GetProperty("from").GetProperty("email").GetString(), StringComparison.Ordinal);
        Assert.Contains(marker, send.Body, StringComparison.Ordinal);
        Assert.True(mail.GetProperty("headers").TryGetProperty(MessageService.ListUnsubscribeHeader, out _), "List-Unsubscribe on the campaign email");
        var message = await WaitForAsync(() => ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.ToAddress == email && m.Direction == Direction.Outbound && m.ProviderMessageId != null)), FlowTimeout, "the campaign message sent");

        Assert.Equal(HttpStatusCode.OK, (await PostSendGridEventsAsync([Event("unsubscribe", email, message.ProviderMessageId!, message.Id)])).StatusCode);
        var optOut = await WaitForAsync(async () => await LatestConsentAsync(tenantId, ContactChannel.Email, email) is { Status: ConsentStatus.OptOut } c ? c : null,
            FlowTimeout, "the email OptOut");
        Assert.Equal(EmailOptOutSources.Unsubscribe, optOut.Source);
        Assert.Single(_sendGrid.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath && r.Body.Contains(email, StringComparison.Ordinal));

        await AssertOtherTenantSawNothingAsync(otherTenantId, null, email);
        Assert.Empty(WorkerErrors(tenantId));
    }

    /// <summary>
    /// The Workers host as deployed with Plan 4's services: the new job kinds (reaper, kill switch, onboarding reconciler, campaign batches) and
    /// consumers (suppression sync) are registered, the keyed provider adapters resolve (with the host's KEK), the provider HttpClients have the
    /// global constraint's timeouts; the host starts (relay, consumers, scheduler), runs a due reaper job, then stops within 15 s, leaves no
    /// consumer and logs no host-level error.
    /// </summary>
    [Fact]
    public async Task Workers_host_starts_with_new_jobs_and_stops_cleanly()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "E2E Host4 " + Guid.NewGuid().ToString("N")[..8]);
        var host = BuildWorkers();

        var hosted = host.Services.GetServices<IHostedService>().ToList();
        Assert.Single(hosted.OfType<OutboxRelay>());
        Assert.Single(hosted.OfType<ConsumerHost>());
        Assert.Single(hosted.OfType<SchedulerHost>());
        var consumers = host.Services.GetServices<IIntegrationEventHandler>().ToList();
        Assert.Single(consumers.OfType<MessageQueuedHandler>());
        Assert.Single(consumers.OfType<SystemSmsHandler>());
        Assert.Single(consumers.OfType<EmailSuppressionSyncHandler>());
        Assert.IsType<TwilioSmsProvider>(host.Services.GetRequiredKeyedService<ISmsProvider>(ProviderKind.Twilio));
        Assert.IsType<SendGridEmailProvider>(host.Services.GetRequiredKeyedService<IEmailProvider>(ProviderKind.SendGrid));
        var http = host.Services.GetRequiredService<IHttpClientFactory>();
        Assert.Equal(TimeSpan.FromSeconds(10), http.CreateClient(TwilioClient.SendClientName).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(10), http.CreateClient(SendGridClient.SendClientName).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), http.CreateClient(TwilioClient.LookupClientName).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), http.CreateClient(TwilioProvisioningClient.ClientName).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), http.CreateClient(SendGridClient.ApiClientName).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), http.CreateClient(SendGridProvisioningClient.ClientName).Timeout);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(tenantId, Guid.NewGuid());
            var kinds = scope.ServiceProvider.GetServices<IScheduledJobHandler>().Select(h => h.Kind).ToHashSet(StringComparer.Ordinal);
            Assert.Superset(new HashSet<string>(StringComparer.Ordinal)
            {
                CrmEvents.MessageSendJob, CrmEvents.MessageReapJob, CrmEvents.ThirdPartyConsentCheckJob, CrmEvents.OnboardingReconcileJob,
                CrmEvents.CampaignSendJob, CrmEvents.ProcessStepJob, CrmEvents.AppointmentReminderJob,
            }, kinds);
        }

        await host.StartAsync();
        await WaitForConsumersAsync(minimum: 1);
        await DrainAsync();

        // A due reaper job for a tenant with nothing in Sending: claimed by dp_scheduler, run as the tenant, completed.
        var refId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageReapJob, refId, DateTime.UtcNow.AddSeconds(-1), default);
            await tx.CommitAsync();
        }

        await WaitUntilAsync(async () => await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT CompletedAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
                ("@t", tenantId), ("@k", CrmEvents.MessageReapJob), ("@r", refId)) is DateTime,
            FlowTimeout, () => "the reaper job completed");

        var stopped = await StopWorkersAsync(host);
        Assert.True(stopped < TimeSpan.FromSeconds(15), $"stop took {stopped}");
        await WaitForConsumersAsync(exactly: 0);
        Assert.Empty(WorkerErrors(tenantId));
        var hostErrors = _workerLogs.Entries.Where(e => e.Level >= LogLevel.Error && e.Scope("TenantId") is null
            && !e.Message.StartsWith("MessageParked", StringComparison.Ordinal)).ToList();
        Assert.True(hostErrors.Count == 0, string.Join("\n", hostErrors.Select(e => e.Category + ": " + e.Message + " " + e.Exception)));
    }
}
