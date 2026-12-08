using System.Net;
using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Twilio;

/// <summary>
/// Plan 4 Task 9 (spec 7.4): Twilio's signed webhooks on the real API host. <c>/webhooks/twilio/{routeKey}/status</c> applies delivery
/// statuses (early callbacks, duplicates, system texts, sends the reaper gave up on), <c>/webhooks/twilio/{routeKey}/sms</c> routes inbound
/// texts by our number; an unknown key or a bad signature is a counted 404; a rotated-out auth token still verifies for 24 h; the CRM's STOP
/// confirmation is suppressed while the provider answers STOP itself.
/// </summary>
[Collection("platform")]
public sealed class TwilioCallbackTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>12:00 EDT: inside the default 08:00-21:00 window.</summary>
    private static readonly DateTime Noon = new(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = Eastern }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    /// <summary>The keyed Twilio adapter for hand-built senders: never actually called (sends are recorded by the tests themselves).</summary>
    private sealed class RecordingSms : ISmsProvider
    {
        public int Sends;
        public int Lookups;

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref Sends);
            return Task.FromResult(new ProviderSendResult("SMtest" + Guid.NewGuid().ToString("N")[..26]));
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No email expected.");
    }

    private static IConfiguration Config => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhooks:PublicBaseUrl"] = ApiFactory.WebhooksPublicBaseUrl }).Build();

    private static IServiceProvider Adapters(ISmsProvider twilio) =>
        new ServiceCollection().AddKeyedSingleton(ProviderKind.Twilio, twilio).BuildServiceProvider();

    private static MessagingProviderResolver Resolver(TimeProvider time, ISmsProvider twilio) =>
        CrmTestData.Resolver(new FakeSettings(), time, new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance), new NoEmail(),
            new MessagingProviderOptions(), Adapters(twilio), Config);

    private static RevocationService Revocations(TimeProvider time) =>
        new(new CustomerService(time), new FakeSettings(), new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance);

    private static MessageSender Sender(TimeProvider time, ISmsProvider twilio) =>
        new(new FakeSettings(), Resolver(time, twilio), Revocations(time), CrmTestData.Usage(new FakeSettings()), CrmTestData.Allowance(new FakeSettings()),
            new SendOptions(), time, NullLogger<MessageSender>.Instance);

    private static SystemSmsSender SystemTexts(TimeProvider time, ISmsProvider twilio) =>
        new(Resolver(time, twilio), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(TwilioTenant Twilio, Guid CustomerId, string Phone, Guid MessageId);

    /// <summary>A Twilio tenant, a customer with a written SMS opt-in and one Queued conversational SMS at the Twilio rooftop.</summary>
    private async Task<Seeded> SeedAsync(bool providerHandlesStopReply = false)
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql, providerHandlesStopReply);
        var phone = TwilioTenant.FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, t.TenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, t.TenantId);
        db.Add(new ContactConsent
        {
            TenantId = t.TenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = Noon.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
        });
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, t.RooftopId, null, Noon.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = t.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = t.Number, ToAddress = phone,
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1), Purpose = MessagePurpose.Conversational,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(t, customerId, phone, message.Id);
    }

    /// <summary>Claims the seeded message on the Twilio connection at <see cref="Noon"/> (left Sending: no provider call).</summary>
    private async Task<SendClaim> ClaimAsync(Seeded s, ISmsProvider twilio)
    {
        await using var db = TenantScope.Create(Sql, s.Twilio.TenantId);
        var claim = await Sender(new FixedTime(Noon), twilio).ClaimAsync(db, s.MessageId, Ct);
        Assert.NotNull(claim);
        Assert.Equal(s.Twilio.ConnectionId, claim.Connection.ConnectionId);
        return claim;
    }

    /// <summary>POSTs a Twilio form to <paramref name="path"/> (with <paramref name="query"/>), signed with <paramref name="token"/> over the public URL.</summary>
    private async Task<HttpResponseMessage> PostAsync(string path, string query, Dictionary<string, string> form, string? token, string? signature = null)
    {
        var client = _api.NewClient();
        var request = new HttpRequestMessage(HttpMethod.Post, path + query) { Content = new FormUrlEncodedContent(form) };
        var sig = signature ?? (token is null ? null : TwilioSignature.Compute(token, ApiFactory.WebhooksPublicBaseUrl + path + query, form));
        if (sig is not null)
            request.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, sig);
        return await client.SendAsync(request);
    }

    private Task<HttpResponseMessage> StatusAsync(
        TwilioTenant t, string sid, string status, Guid? ourId = null, string? errorCode = null, string? token = null)
    {
        var form = new Dictionary<string, string>
        {
            ["AccountSid"] = Testing.Api.FakeProviders.FakeTwilio.AccountSid, ["MessageSid"] = sid, ["SmsSid"] = sid, ["MessageStatus"] = status,
            ["SmsStatus"] = status, ["To"] = "+15550000002", ["From"] = t.Number, ["ApiVersion"] = "2010-04-01",
        };
        if (errorCode is not null)
            form["ErrorCode"] = errorCode;
        return PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), ourId is { } id ? $"?m={id:N}" : "", form, token ?? t.AuthToken);
    }

    private Task<HttpResponseMessage> InboundAsync(TwilioTenant t, string from, string body, string sid, string? token = null) =>
        PostAsync(TwilioSmsProvider.InboundPath(t.RouteKey), "", new Dictionary<string, string>
        {
            ["AccountSid"] = Testing.Api.FakeProviders.FakeTwilio.AccountSid, ["MessageSid"] = sid, ["SmsSid"] = sid, ["From"] = from, ["To"] = t.Number,
            ["Body"] = body, ["NumMedia"] = "0", ["NumSegments"] = "1", ["ApiVersion"] = "2010-04-01",
        }, token ?? t.AuthToken);

    private static string Sid() => "SMtest" + Guid.NewGuid().ToString("N")[..26];

    private async Task<Message> MessageAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private async Task<int> SmsUnitsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessageUsage>().Where(u => u.Channel == ProviderChannel.Sms).SumAsync(u => (int?)u.Units) ?? 0;
    }

    private async Task<int> ReceiptsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderEventReceipt>().CountAsync();
    }

    private static async Task AssertOkAsync(HttpResponseMessage response, string? body = "")
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {text}");
        if (body is not null)
            Assert.Equal(body, text);
    }

    // ---------------------------------------------------------------- routing and verification

    [Fact]
    public async Task Unknown_route_key_404()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var limiter = _api.Services.GetRequiredService<IRateLimiter>();
        var ipKey = _api.Services.GetRequiredService<RedisKeys>().Global("rl:intake:sms:ip:unknown");
        var before = (await limiter.PeekAsync(ipKey, MessageWebhookLimit, Ct)).Remaining;
        var form = new Dictionary<string, string> { ["MessageSid"] = Sid(), ["MessageStatus"] = "delivered" };

        // A well-formed key that was never issued, signed with the right token: 404 and nothing more.
        var unknownKey = "AAAAAAAAAAAAAAAAAAAAAA";
        var unknown = await PostAsync(TwilioSmsProvider.StatusPath(unknownKey), "", form, t.AuthToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // The right key with a bad, missing or forged signature; a malformed key; a JSON body: all 404, indistinguishable from an unknown key.
        var badSignature = await PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), "", form, "fake-wrong-token");
        Assert.Equal(HttpStatusCode.NotFound, badSignature.StatusCode);
        Assert.Equal(await ProblemAsync(unknown), await ProblemAsync(badSignature));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), "", form, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), "", form, null, "AAAA")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(TwilioSmsProvider.InboundPath("short"), "", form, t.AuthToken)).StatusCode);
        // Signed over another URL (the query changed after signing).
        var signedElsewhere = TwilioSignature.Compute(t.AuthToken, ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.StatusPath(t.RouteKey) + "?m=1", form);
        Assert.Equal(HttpStatusCode.NotFound,
            (await PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), "?m=2", form, null, signedElsewhere)).StatusCode);
        var json = new HttpRequestMessage(HttpMethod.Post, TwilioSmsProvider.StatusPath(t.RouteKey)) { Content = System.Net.Http.Json.JsonContent.Create(form) };
        json.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, TwilioSignature.Compute(t.AuthToken, ApiFactory.WebhooksPublicBaseUrl + TwilioSmsProvider.StatusPath(t.RouteKey), form));
        Assert.Equal(HttpStatusCode.NotFound, (await _api.NewClient().SendAsync(json)).StatusCode);

        // Fix round 1 (I2): an unknown or malformed key counts against the client IP (the shared, failure-only bucket); a bad request on a
        // key that resolves counts against that route key only. Nothing was recorded for the tenant.
        var after = (await limiter.PeekAsync(ipKey, MessageWebhookLimit, Ct)).Remaining;
        Assert.Equal(before - 2, after);
        var routeBucket = DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.RouteKeyFailureBucket(_api.Services.GetRequiredService<RedisKeys>(), t.RouteKey);
        Assert.Equal(RouteLimit - 5, (await limiter.PeekAsync(routeBucket, RouteLimit, Ct)).Remaining);
        Assert.Equal(0, await ReceiptsAsync(t.TenantId));

        // The same request, correctly signed for the real key: 200 (an unknown message), and a verified request is never counted.
        await AssertOkAsync(await PostAsync(TwilioSmsProvider.StatusPath(t.RouteKey), "", form, t.AuthToken));
        Assert.Equal(after, (await limiter.PeekAsync(ipKey, MessageWebhookLimit, Ct)).Remaining);
    }

    /// <summary>A 404's generic problem (type, title, detail), without the per-request trace and correlation ids.</summary>
    private static async Task<string> ProblemAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (body.Length == 0)
            return "";
        var root = System.Text.Json.JsonDocument.Parse(body).RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var v) ? v.ToString() : null;
        return $"{Text("type")}|{Text("title")}|{Text("detail")}";
    }

    private const int MessageWebhookLimit = DealerPlatform.Api.Endpoints.Crm.MessageWebhookEndpoints.PerIpFailureLimit;

    private const int RouteLimit = DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.PerRouteKeyFailureLimit;

    [Fact]
    public async Task Callback_signed_with_rotated_token_accepted_within_24h()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        var claim = await ClaimAsync(s, twilio);
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            Assert.Equal(SendOutcome.Sent, await Sender(new FixedTime(Noon), twilio).RecordOutcomeAsync(db, s.MessageId, claim.Attempt,
                new ProviderSendResult("SMtest00000000000000000000rot01", 1), null, Ct));
        await s.Twilio.RotateAsync(_api, Sql, TwilioTenant.RotatedToken);

        // Twilio may still sign with the old token for a while: accepted; the new token too.
        await AssertOkAsync(await StatusAsync(s.Twilio, "SMtest00000000000000000000rot01", "sent", s.MessageId, token: TwilioTenant.Token));
        await AssertOkAsync(await StatusAsync(s.Twilio, "SMtest00000000000000000000rot01", "delivered", s.MessageId, token: TwilioTenant.RotatedToken));
        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);

        // A retired version that no longer decrypts is skipped (carried requirement 3): the current token still verifies.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.Twilio.TenantId))
            await Db.ExecAsync(admin, """
                UPDATE integration.ProviderConnectionSecret SET Ciphertext = Ciphertext + 0x00
                WHERE TenantId = @t AND ConnectionId = @c AND RetiredAt IS NOT NULL
                """, ("@t", s.Twilio.TenantId), ("@c", s.Twilio.ConnectionId));
        ((MemoryCache)_api.Services.GetRequiredService<IMemoryCache>()).Compact(1.0);
        await AssertOkAsync(await StatusAsync(s.Twilio, "SMtest00000000000000000000rot01", "read", s.MessageId, token: TwilioTenant.RotatedToken));
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(s.Twilio, "SMtest00000000000000000000rot01", "read", s.MessageId, token: TwilioTenant.Token)).StatusCode);

        // More than 24 h after the rotation the old token is refused.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.Twilio.TenantId))
            await Db.ExecAsync(admin, """
                UPDATE integration.ProviderConnectionSecret SET Ciphertext = SUBSTRING(Ciphertext, 1, DATALENGTH(Ciphertext) - 1),
                    RetiredAt = DATEADD(HOUR, -25, SYSUTCDATETIME())
                WHERE TenantId = @t AND ConnectionId = @c AND RetiredAt IS NOT NULL
                """, ("@t", s.Twilio.TenantId), ("@c", s.Twilio.ConnectionId));
        ((MemoryCache)_api.Services.GetRequiredService<IMemoryCache>()).Compact(1.0);
        Assert.Equal(HttpStatusCode.NotFound,
            (await StatusAsync(s.Twilio, "SMtest00000000000000000000rot01", "sent", s.MessageId, token: TwilioTenant.Token)).StatusCode);
    }

    // ---------------------------------------------------------------- inbound

    [Fact]
    public async Task Inbound_stop_routes_to_rooftop_and_opts_out()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var phone = TwilioTenant.FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, t.TenantId, "Sam", "Quill", [], [phone]);
        var sid = Sid();

        var response = await InboundAsync(t, phone, "STOP", sid);
        await AssertOkAsync(response, TwilioCallbackTestsTwiml);
        Assert.StartsWith("text/xml", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);

        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            var optOut = await db.Set<ContactConsent>().AsNoTracking()
                .SingleAsync(c => c.Channel == ContactChannel.Sms && c.ContactPoint == phone && c.Status == ConsentStatus.OptOut);
            Assert.Equal((customerId, InboundMessageService.SmsKeywordSource, "sms:" + sid, ConsentBasis.InboundInitiated),
                (optOut.CustomerId, optOut.Source, optOut.EvidenceRef, optOut.Basis));
            // The confirmation is requested for the rooftop the number routes to (R5).
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t.TenantId);
            var events = await Db.QueryAsync(admin,
                "SELECT RooftopId FROM platform.OutboxMessage WHERE TenantId = @t AND RoutingKey = @e", ("@t", t.TenantId), ("@e", CrmEvents.SystemSmsRequested));
            Assert.Equal(t.RooftopId, (Guid)Assert.Single(events)[0]!);
        }

        // Twilio redelivers the same message: answered the same, nothing written twice.
        await AssertOkAsync(await InboundAsync(t, phone, "STOP", sid), TwilioCallbackTestsTwiml);
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            Assert.Equal(1, await db.Set<ContactConsent>().CountAsync(c => c.ContactPoint == phone && c.Status == ConsentStatus.OptOut));
        Assert.Equal(1, await ReceiptsAsync(t.TenantId));

        // An ordinary reply is appended to the customer's conversation at that rooftop.
        await AssertOkAsync(await InboundAsync(t, phone, "See you at 3", Sid()), TwilioCallbackTestsTwiml);
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            Assert.True(await db.Set<Message>().AnyAsync(m => m.Direction == Direction.Inbound && m.FromAddress == phone
                && db.Set<Conversation>().Any(c => c.Id == m.ConversationId && c.RooftopId == t.RooftopId)));
    }

    private const string TwilioCallbackTestsTwiml = DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.EmptyTwiml;

    [Fact]
    public async Task Provider_handles_stop_reply_suppresses_confirmation()
    {
        foreach (var handles in new[] { true, false })
        {
            var t = await TwilioTenant.CreateAsync(_api, Sql, providerHandlesStopReply: handles);
            var phone = TwilioTenant.FictionalPhone();
            await AssertOkAsync(await InboundAsync(t, phone, "STOP", Sid()), TwilioCallbackTestsTwiml);
            Guid consentId;
            await using (var db = TenantScope.Create(Sql, t.TenantId))
                consentId = await db.Set<ContactConsent>()
                    .Where(c => c.ContactPoint == phone && c.Status == ConsentStatus.OptOut).Select(c => c.Id).SingleAsync();

            // The consumer's send of the confirmation the inbound STOP requested.
            var twilio = new RecordingSms();
            await using (var db = TenantScope.Create(Sql, t.TenantId))
                await SystemTexts(new FixedTime(Noon), twilio).SendAsync(db,
                    new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, t.RooftopId, ConsentId: consentId), Ct);

            await using (var db = TenantScope.Create(Sql, t.TenantId))
            {
                var row = await db.Set<SystemSmsRequest>().AsNoTracking().SingleAsync(r => r.Kind == SystemSmsKinds.OptOutConfirmation);
                if (handles)
                {
                    // The opt-out is recorded, but Twilio already confirmed it: no second text, nothing metered.
                    Assert.Equal(0, twilio.Sends);
                    Assert.Equal((SystemSmsSender.ProviderHandlesStopReplyReason, (DateTime?)null), (row.FailureReason, row.SentAt));
                    Assert.NotNull(row.FailedAt);
                    Assert.Equal(0, await SmsUnitsAsync(t.TenantId));
                }
                else
                {
                    Assert.Equal(1, twilio.Sends);
                    Assert.NotNull(row.SentAt);
                }
            }
        }
    }

    // ---------------------------------------------------------------- status callbacks

    [Fact]
    public async Task Status_callback_before_outcome_is_applied()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        var claim = await ClaimAsync(s, twilio);
        const string sid = "SMtest0000000000000000000early1";

        // Twilio's callback beats our outcome's commit: stored as pending, the message stays Sending.
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "sent", s.MessageId));
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "delivered", s.MessageId));
        var pending = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sending, (string?)null, (DeliveryStatus?)DeliveryStatus.Delivered, sid),
            (pending.DeliveryStatus, pending.ProviderMessageId, pending.PendingProviderStatus, pending.PendingProviderMessageId));
        Assert.Equal(0, await SmsUnitsAsync(s.Twilio.TenantId));

        // The outcome: Sent (metered once, Twilio's segment count), then the pending Delivered applied and cleared.
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            Assert.Equal(SendOutcome.Sent, await Sender(new FixedTime(Noon), twilio).RecordOutcomeAsync(db, s.MessageId, claim.Attempt,
                new ProviderSendResult(sid, 2), null, Ct));
        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, sid, (DeliveryStatus?)null, (string?)null, (string?)null),
            (message.DeliveryStatus, message.ProviderMessageId, message.PendingProviderStatus, message.PendingProviderMessageId, message.PendingProviderErrorCode));
        Assert.Equal(2, await SmsUnitsAsync(s.Twilio.TenantId));
    }

    [Fact]
    public async Task Early_failed_callback_settles_through_reaper_without_lookup()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        await ClaimAsync(s, twilio);
        const string sid = "SMtest0000000000000000000early2";

        // The provider call's outcome was never recorded (unknown); Twilio's callbacks arrive: accepted, then failed by the carrier.
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "queued", s.MessageId));
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "undelivered", s.MessageId, errorCode: "30007"));

        // After the lease the reaper takes the callback as proof (no lookup): Sent once (metered), then the pending Failed with its code.
        var after = Noon.AddMinutes(6);
        var reaper = new SendReaperJobHandler(Sender(new FixedTime(after), twilio), SystemTexts(new FixedTime(after), twilio),
            new MessagingProviderAdapters(new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance), new NoEmail(), Adapters(twilio)),
            new SendOptions(), new FixedTime(after), NullLogger<SendReaperJobHandler>.Instance);
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await reaper.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), s.Twilio.TenantId, CrmEvents.MessageReapJob, s.MessageId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        Assert.Equal(0, twilio.Lookups);
        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, sid, "30007", (DeliveryStatus?)null), (message.DeliveryStatus, message.ProviderMessageId, message.ProviderFailureCode, message.PendingProviderStatus));
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
    }

    [Fact]
    public async Task Duplicate_status_callback_is_idempotent()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        var claim = await ClaimAsync(s, twilio);
        const string sid = "SMtest00000000000000000000dup01";
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            await Sender(new FixedTime(Noon), twilio).RecordOutcomeAsync(db, s.MessageId, claim.Attempt, new ProviderSendResult(sid, 1), null, Ct);

        // Matched by Twilio's id alone (no m): the carrier's complaint code is recorded for the kill switch (carried requirement 9).
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "undelivered", errorCode: "30007"));
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "undelivered", errorCode: "30007"));
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "undelivered", s.MessageId, errorCode: "30007"));
        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, "30007"), (message.DeliveryStatus, message.ProviderFailureCode));
        // One receipt per (MessageSid, MessageStatus): the redeliveries were recognised.
        Assert.Equal(1, await ReceiptsAsync(s.Twilio.TenantId));
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            Assert.Equal($"{sid}:undelivered", await db.Set<ProviderEventReceipt>().Select(r => r.EventId).SingleAsync());

        // A stale "sent" after the failure changes nothing; usage stays at the one Sent transition.
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "sent", s.MessageId));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
    }

    [Fact]
    public async Task Callback_from_another_connections_webhook_is_ignored()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        var claim = await ClaimAsync(s, twilio);
        const string sid = "SMtest0000000000000000000other1";
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            await Sender(new FixedTime(Noon), twilio).RecordOutcomeAsync(db, s.MessageId, claim.Attempt, new ProviderSendResult(sid, 1), null, Ct);

        // A second Twilio connection of the same tenant (tenant level), with its own route key and token.
        string otherKey;
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
        {
            var connections = _api.Services.GetRequiredService<ProviderConnectionService>();
            var created = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, s.Twilio.TenantId, null, ProviderKind.Twilio,
                ProviderChannel.Sms, s.Twilio.Config, Ct));
            otherKey = created.WebhookRouteKey!;
            await connections.PutSecretAsync(db, s.Twilio.TenantId, created.ConnectionId,
                new ProviderCredentials("fake-twilio-token-other-5555", null, null, null), "test", Ct);
        }

        // Correctly signed for that connection, naming our message: verified (200), but the message sent on the first connection is untouched.
        var other = s.Twilio with { RouteKey = otherKey, AuthToken = "fake-twilio-token-other-5555" };
        await AssertOkAsync(await StatusAsync(other, sid, "undelivered", s.MessageId, errorCode: "30007"));
        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, (string?)null), (message.DeliveryStatus, message.ProviderFailureCode));

        // Its own connection's webhook applies it.
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "undelivered", s.MessageId, errorCode: "30007"));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);
    }

    [Fact]
    public async Task Callback_for_message_the_reaper_failed_marks_sent_once()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        await ClaimAsync(s, twilio);

        // The reaper gave up: lookups unknown past the grace → Failed (send-outcome-unknown), never resent.
        var after = Noon.AddMinutes(16);
        var reaper = new SendReaperJobHandler(Sender(new FixedTime(after), twilio), SystemTexts(new FixedTime(after), twilio),
            new MessagingProviderAdapters(new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance), new NoEmail(), Adapters(twilio)),
            new SendOptions(), new FixedTime(after), NullLogger<SendReaperJobHandler>.Instance);
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await reaper.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), s.Twilio.TenantId, CrmEvents.MessageReapJob, s.MessageId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Equal(0, await SmsUnitsAsync(s.Twilio.TenantId));

        // Twilio's callback proves it was accepted: Sent through MarkSentAsync (metered once), then Delivered, with a timeline note.
        const string sid = "SMtest0000000000000000000late01";
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "delivered", s.MessageId));
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "sent", s.MessageId));
        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, sid, Noon, 1), (message.DeliveryStatus, message.ProviderMessageId, message.SentAt, message.SendAttempt));
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
        Assert.Equal(0, twilio.Sends);
        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            Assert.Single(await db.Set<Activity>().Where(a => a.CustomerId == s.CustomerId && a.Outcome == DeliveryCallbackService.ConfirmedLateOutcome).ToListAsync());
    }

    [Fact]
    public async Task Status_callbacks_cover_system_texts()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var sent = new SystemSmsRequest
        {
            TenantId = t.TenantId, RooftopId = t.RooftopId, To = TwilioTenant.FictionalPhone(), Kind = SystemSmsKinds.Help, ProviderMessageId = Sid(),
            SendAttempt = 1, SendingStartedAt = Noon, SentAt = Noon, OutboundProviderMessageId = "SMtest000000000000000000sys001", FromAddress = t.Number,
        };
        var sending = new SystemSmsRequest
        {
            TenantId = t.TenantId, RooftopId = t.RooftopId, To = TwilioTenant.FictionalPhone(), Kind = SystemSmsKinds.Help, ProviderMessageId = Sid(),
            SendAttempt = 1, SendingStartedAt = Noon, SendLeaseUntil = Noon.AddMinutes(5), FromAddress = t.Number, BodyHash = new byte[32],
        };
        var givenUp = new SystemSmsRequest
        {
            TenantId = t.TenantId, RooftopId = t.RooftopId, To = TwilioTenant.FictionalPhone(), Kind = SystemSmsKinds.Help, ProviderMessageId = Sid(),
            SendAttempt = 1, SendingStartedAt = Noon, FailedAt = Noon.AddMinutes(16), FailureReason = MessageSender.UnknownOutcomeReason, FromAddress = t.Number,
        };
        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            db.AddRange(sent, sending, givenUp);
            await db.SaveChangesAsync();
        }

        // By MessageSid (the system text's OutboundProviderMessageId): failed after acceptance → the code.
        await AssertOkAsync(await StatusAsync(t, "SMtest000000000000000000sys001", "failed", errorCode: "30007"));
        // By m (a crm.SystemSmsRequest id) before the outcome: pending, applied by the outcome.
        await AssertOkAsync(await StatusAsync(t, "SMtest000000000000000000sys002", "failed", sending.Id, errorCode: "30003"));
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            Assert.Equal(SendOutcome.Sent, await SystemTexts(new FixedTime(Noon), new RecordingSms()).RecordOutcomeAsync(db, sending.Id, 1,
                new ProviderSendResult("SMtest000000000000000000sys002", 1), null, Ct));
        // By m after the reaper gave up on it: Sent (metered once), never resent.
        await AssertOkAsync(await StatusAsync(t, "SMtest000000000000000000sys003", "delivered", givenUp.Id));

        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            var rows = await db.Set<SystemSmsRequest>().AsNoTracking().ToDictionaryAsync(r => r.Id);
            Assert.Equal("30007", rows[sent.Id].ProviderFailureCode);
            Assert.Equal(("30003", "SMtest000000000000000000sys002", (DeliveryStatus?)null),
                (rows[sending.Id].ProviderFailureCode, rows[sending.Id].OutboundProviderMessageId, rows[sending.Id].PendingProviderStatus));
            Assert.Equal(("SMtest000000000000000000sys003", (DateTime?)null, (DateTime?)Noon),
                (rows[givenUp.Id].OutboundProviderMessageId, rows[givenUp.Id].FailedAt, rows[givenUp.Id].SentAt));
        }

        // Two Sent transitions metered (the outcome's 1 segment and the late confirmation's computed count), the already-Sent row none.
        Assert.Equal(2, await SmsUnitsAsync(t.TenantId));
    }

    // ---------------------------------------------------------------- fix round 1

    /// <summary>I2: Twilio's egress IPs are shared by every tenant: an exhausted IP bucket never blocks a verified request.</summary>
    [Fact]
    public async Task Verified_webhook_is_never_rate_limited()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var limiter = _api.Services.GetRequiredService<IRateLimiter>();
        var ipKey = _api.Services.GetRequiredService<RedisKeys>().Global("rl:intake:sms:ip:unknown");
        for (var i = 0; i < MessageWebhookLimit; i++)
            await limiter.HitAsync(ipKey, MessageWebhookLimit, TimeSpan.FromMinutes(1), Ct);

        // Unknown keys from that IP are refused (429) ...
        var form = new Dictionary<string, string> { ["MessageSid"] = Sid(), ["MessageStatus"] = "sent" };
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(TwilioSmsProvider.StatusPath("AAAAAAAAAAAAAAAAAAAAAA"), "", form, t.AuthToken)).StatusCode);

        // ... but a correctly signed STOP on a real key goes through and opts out.
        var phone = TwilioTenant.FictionalPhone();
        await AssertOkAsync(await InboundAsync(t, phone, "STOP", Sid()), TwilioCallbackTestsTwiml);
        await using var db = TenantScope.Create(Sql, t.TenantId);
        Assert.True(await db.Set<ContactConsent>().AnyAsync(c => c.ContactPoint == phone && c.Status == ConsentStatus.OptOut));
    }

    /// <summary>I2: bad signatures on one tenant's route key are counted against that key, never against another tenant's.</summary>
    [Fact]
    public async Task Bad_signatures_count_per_route_key()
    {
        var a = await TwilioTenant.CreateAsync(_api, Sql);
        var b = await TwilioTenant.CreateAsync(_api, Sql);
        var limiter = _api.Services.GetRequiredService<IRateLimiter>();
        var keys = _api.Services.GetRequiredService<RedisKeys>();
        var form = new Dictionary<string, string> { ["MessageSid"] = Sid(), ["MessageStatus"] = "sent" };
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(TwilioSmsProvider.StatusPath(a.RouteKey), "", form, "fake-rotated-away-token")).StatusCode);

        Assert.Equal(RouteLimit - 3, (await limiter.PeekAsync(DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.RouteKeyFailureBucket(keys, a.RouteKey), RouteLimit, Ct)).Remaining);
        Assert.Equal(RouteLimit, (await limiter.PeekAsync(DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.RouteKeyFailureBucket(keys, b.RouteKey), RouteLimit, Ct)).Remaining);
        Assert.Equal(MessageWebhookLimit,
            (await limiter.PeekAsync(keys.Global("rl:intake:sms:ip:unknown"), MessageWebhookLimit, Ct)).Remaining);
        await AssertOkAsync(await StatusAsync(b, Sid(), "sent"));
    }

    /// <summary>M2: an anonymous webhook carrying an impersonation header is the same counted 404, never a 503.</summary>
    [Fact]
    public async Task Impersonation_header_on_webhook_is_404()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var form = new Dictionary<string, string> { ["MessageSid"] = Sid(), ["MessageStatus"] = "sent" };
        var path = TwilioSmsProvider.StatusPath(t.RouteKey);
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, TwilioSignature.Compute(t.AuthToken, ApiFactory.WebhooksPublicBaseUrl + path, form));
        request.Headers.TryAddWithoutValidation(TenantResolutionMiddleware.ImpersonationHeader, t.TenantId.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await _api.NewClient().SendAsync(request)).StatusCode);
    }

    /// <summary>M1: a refused (Transient) outcome after a callback already proved acceptance settles as Sent, never requeues.</summary>
    [Fact]
    public async Task Failure_outcome_with_callback_proof_settles_sent()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        var claim = await ClaimAsync(s, twilio);
        const string sid = "SMtest0000000000000000000proof1";
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "delivered", s.MessageId));

        await using (var db = TenantScope.Create(Sql, s.Twilio.TenantId))
            Assert.Equal(SendOutcome.Sent, await Sender(new FixedTime(Noon), twilio).RecordOutcomeAsync(db, s.MessageId, claim.Attempt, null,
                new ProviderSendException(ProviderFailureKind.Transient, "twilio-http-503"), Ct));

        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, sid, (string?)null), (message.DeliveryStatus, message.ProviderMessageId, message.PendingProviderMessageId));
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
    }

    /// <summary>M1: a proving callback for a message the reaper requeued settles it as Sent and cancels the resend.</summary>
    [Fact]
    public async Task Callback_for_requeued_message_settles_sent_and_cancels_resend()
    {
        var s = await SeedAsync();
        var twilio = new NotFoundSms();
        await ClaimAsync(s, twilio);
        await ReapAsync(s, twilio, Noon.AddMinutes(16));
        var requeued = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal(DeliveryStatus.Queued, requeued.DeliveryStatus);
        Assert.NotNull(await SendJobDueAsync(s));

        const string sid = "SMtest000000000000000000requeue";
        await AssertOkAsync(await StatusAsync(s.Twilio, sid, "delivered", s.MessageId));

        var message = await MessageAsync(s.Twilio.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, sid, 1), (message.DeliveryStatus, message.ProviderMessageId, message.SendAttempt));
        Assert.Null(await SendJobDueAsync(s));
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
        Assert.Equal(0, twilio.Sends);
    }

    /// <summary>M3: a late "failed 21610" for a send the reaper gave up on records the CRM opt-out, as the after-Sent path does.</summary>
    [Fact]
    public async Task Late_opt_out_failure_records_opt_out()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        await ClaimAsync(s, twilio);
        await ReapAsync(s, twilio, Noon.AddMinutes(16));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);

        await AssertOkAsync(await StatusAsync(s.Twilio, "SMtest00000000000000000late2161", "failed", s.MessageId, errorCode: "21610"));

        await using var db = TenantScope.Create(Sql, s.Twilio.TenantId);
        var optOut = await db.Set<ContactConsent>().AsNoTracking()
            .SingleAsync(c => c.ContactPoint == s.Phone && c.Status == ConsentStatus.OptOut);
        Assert.Equal((MessageSender.ProviderOptOutSource, $"21610;message:{s.MessageId}"), (optOut.Source, optOut.EvidenceRef));
        Assert.Equal("21610", (await MessageAsync(s.Twilio.TenantId, s.MessageId)).ProviderFailureCode);
    }

    /// <summary>M5: an inbound text to a number with no inbound address is stored as an inbound failure; Twilio still gets 200 and empty TwiML.</summary>
    [Fact]
    public async Task Unrouted_inbound_is_stored()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var form = new Dictionary<string, string>
        {
            ["MessageSid"] = Sid(), ["From"] = TwilioTenant.FictionalPhone(), ["To"] = TwilioTenant.FictionalPhone(), ["Body"] = "hello",
        };
        await AssertOkAsync(await PostAsync(TwilioSmsProvider.InboundPath(t.RouteKey), "", form, t.AuthToken), TwilioCallbackTestsTwiml);
        await using var db = TenantScope.Create(Sql, t.TenantId);
        var failure = await db.Set<InboundFailure>().AsNoTracking().SingleAsync();
        Assert.Equal((ContactChannel.Sms, DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints.UnroutedReason), (failure.Channel, failure.Reason));
    }

    /// <summary>M6: a rotated-out route key keeps resolving for 7 days (late delivery receipts), then 404.</summary>
    [Fact]
    public async Task Retired_route_key_resolves_for_seven_days()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        string newKey;
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            newKey = await _api.Services.GetRequiredService<ProviderWebhookRouteService>().CreateAsync(db, t.TenantId, t.ConnectionId, ProviderKind.Twilio, Ct);
        Assert.NotEqual(t.RouteKey, newKey);

        async Task SetRetiredAsync(int days)
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString);
            await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(DAY, @d, SYSUTCDATETIME()) WHERE RouteKeyHash = @h",
                ("@d", -days), ("@h", ProviderWebhookRouteService.Hash(t.RouteKey)));
        }

        await SetRetiredAsync(6);
        await AssertOkAsync(await StatusAsync(t, Sid(), "sent"));
        await AssertOkAsync(await StatusAsync(t with { RouteKey = newKey }, Sid(), "sent"));
        await SetRetiredAsync(8);
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(t, Sid(), "sent")).StatusCode);
    }

    /// <summary>M8: activating a connection that has no route key (created before keys existed) issues one.</summary>
    [Fact]
    public async Task Activation_ensures_a_route_key()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql, activate: false);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString))
            await Db.ExecAsync(admin, "DELETE integration.ProviderWebhookRoute WHERE ConnectionId = @c", ("@c", t.ConnectionId));
        var routes = new ProviderWebhookRouteService(_api.Services.GetRequiredService<DealerPlatform.Security.Encryption.IFieldEncryptor>(),
            new MemoryCache(new MemoryCacheOptions()), _api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>());
        Assert.Null(await routes.GetActiveKeyAsync(t.TenantId, t.ConnectionId, Ct));

        await using (var db = TenantScope.Create(Sql, t.TenantId))
            Assert.IsType<ConnectionWriteResult.Ok>(await _api.Services.GetRequiredService<ProviderConnectionService>()
                .SetStatusAsync(db, t.ConnectionId, ProviderConnectionStatus.Active, null, Ct));
        Assert.NotNull(await routes.GetActiveKeyAsync(t.TenantId, t.ConnectionId, Ct));
    }

    /// <summary>M10: tenant A's route key naming tenant B's message id changes nothing at B.</summary>
    [Fact]
    public async Task Cross_tenant_message_id_changes_nothing()
    {
        var b = await SeedAsync();
        var twilio = new RecordingSms();
        await ClaimAsync(b, twilio);
        var a = await TwilioTenant.CreateAsync(_api, Sql);

        await AssertOkAsync(await StatusAsync(a, "SMtest000000000000000000xtenant", "delivered", b.MessageId));

        var message = await MessageAsync(b.Twilio.TenantId, b.MessageId);
        Assert.Equal((DeliveryStatus.Sending, (string?)null, (DeliveryStatus?)null),
            (message.DeliveryStatus, message.ProviderMessageId, message.PendingProviderStatus));
    }

    /// <summary>M10: two identical callbacks processed at the same time apply exactly once (one Sent transition, one meter).</summary>
    [Fact]
    public async Task Concurrent_duplicate_callbacks_apply_once()
    {
        var s = await SeedAsync();
        var twilio = new RecordingSms();
        await ClaimAsync(s, twilio);
        await ReapAsync(s, twilio, Noon.AddMinutes(16));
        const string sid = "SMtest00000000000000000000conc1";

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StatusAsync(s.Twilio, sid, "delivered", s.MessageId)));
        foreach (var r in responses)
            await AssertOkAsync(r);

        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.Twilio.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Equal(1, await SmsUnitsAsync(s.Twilio.TenantId));
        Assert.Equal(1, await ReceiptsAsync(s.Twilio.TenantId));
        await using var db = TenantScope.Create(Sql, s.Twilio.TenantId);
        Assert.Single(await db.Set<Activity>().Where(x => x.CustomerId == s.CustomerId && x.Outcome == DeliveryCallbackService.ConfirmedLateOutcome).ToListAsync());
    }

    private sealed class NotFoundSms : ISmsProvider
    {
        public int Sends;

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref Sends);
            return Task.FromResult(new ProviderSendResult("SMtest" + Guid.NewGuid().ToString("N")[..26]));
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            Task.FromResult<SendLookupResult>(new SendLookupResult.NotFound());
    }

    /// <summary>Runs <c>crm.message.reap</c> for the seeded message at <paramref name="at"/>, as the scheduler host does.</summary>
    private async Task ReapAsync(Seeded s, ISmsProvider twilio, DateTime at)
    {
        var reaper = new SendReaperJobHandler(Sender(new FixedTime(at), twilio), SystemTexts(new FixedTime(at), twilio),
            new MessagingProviderAdapters(new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance), new NoEmail(), Adapters(twilio)),
            new SendOptions(), new FixedTime(at), NullLogger<SendReaperJobHandler>.Instance);
        await using var db = TenantScope.Create(Sql, s.Twilio.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await reaper.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), s.Twilio.TenantId, CrmEvents.MessageReapJob, s.MessageId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<DateTime?> SendJobDueAsync(Seeded s)
    {
        var rows = await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
            ("@t", s.Twilio.TenantId), ("@k", CrmEvents.MessageSendJob), ("@r", s.MessageId));
        return rows.Count == 0 ? null : (DateTime)rows[0][0]!;
    }

    // ---------------------------------------------------------------- secret access (carried requirement 2)

    private sealed class Deny : ISecretAccessGuard
    {
        public bool MayReadSecrets => false;
    }

    [Fact]
    public async Task Secret_reads_refused_while_impersonating()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var reader = new ConnectionSecretReader(_api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            _api.Services.GetRequiredService<DealerPlatform.Security.Encryption.IFieldEncryptor>(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ConnectionSecretReader>.Instance, new Deny());
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => reader.GetAsync(t.TenantId, t.ConnectionId, t.SecretVersion, Ct));
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => reader.GetVerificationSetAsync(t.TenantId, t.ConnectionId, Ct));

        // The API's guard: an impersonation header (the ops endpoints' check) refuses; an anonymous webhook request may read.
        using var scope = _api.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var guard = new ImpersonationSecretAccessGuard(new HttpContextAccessor { HttpContext = context });
        Assert.True(guard.MayReadSecrets);
        context.Request.Headers[TenantResolutionMiddleware.ImpersonationHeader] = t.TenantId.ToString();
        Assert.False(guard.MayReadSecrets);
        Assert.IsType<ImpersonationSecretAccessGuard>(_api.Services.GetRequiredService<ISecretAccessGuard>());
    }
}
