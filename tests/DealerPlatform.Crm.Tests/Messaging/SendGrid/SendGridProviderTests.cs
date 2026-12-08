using System.Net;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.SendGrid;

/// <summary>
/// Plan 4 Task 11: the SendGrid email adapter against <see cref="FakeSendGrid"/> (no live calls): the send request (From with the rooftop's
/// name, Reply-To the crm inbound address, the RFC 8058 headers, <c>custom_args.dp_message_id</c>), the signed event webhook's signature and
/// replay window, error classification (carried rule: anything after the request may have reached SendGrid is Unknown, never Transient), and
/// the reaper's lookup (always Unknown, spec call 2).
/// </summary>
[Collection("platform")]
public sealed class SendGridProviderTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Noon = new(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active,
                new Dictionary<string, string> { ["TimeZone"] = Eastern, [EmailFooter.PostalAddressKey] = "1 Test Way, Testville" }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private SendGridEmailProvider Provider(FakeSendGrid fake) =>
        new(new SendGridClient(fake.Factory), _api.Services.GetRequiredService<ConnectionSecretReader>(), NullLogger<SendGridEmailProvider>.Instance);

    private static OutboundEmail Email(string? subject = "Your quote") =>
        new(Guid.NewGuid(), "store@group.dealer.example", "pat@example.com", subject, "<p>Hello</p>")
        {
            FromName = "Test Motors", ReplyTo = "crm@dealer.example",
        };

    // ---------------------------------------------------------------- send

    /// <summary>The whole send path: a queued marketing email claimed at the SendGrid rooftop and sent through the adapter.</summary>
    [Fact]
    public async Task Send_includes_headers_custom_args_reply_to()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var to = SendGridTenant.FictionalEmail();
        var customerId = await CrmTestData.CustomerAsync(Sql, t.TenantId, "Pat", "Zebulon", [to]);
        Guid messageId;
        string rooftopName;
        const string unsubscribe = ApiFactory.UnsubscribePublicBaseUrl + "/u/fake-token";
        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            rooftopName = await db.Set<Rooftop>().Where(r => r.Id == t.RooftopId).Select(r => r.Name).SingleAsync();
            db.Add(new ContactConsent
            {
                TenantId = t.TenantId, CustomerId = customerId, Channel = ContactChannel.Email, ContactPoint = to, Status = ConsentStatus.OptIn,
                Source = "test", CapturedAt = Noon.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
            });
            var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Email, t.RooftopId, null, Noon.AddMinutes(-1), Ct);
            var message = new Message
            {
                TenantId = t.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = t.From, ToAddress = to,
                Subject = "Spring deals", Body = "<p>Hi Pat</p>", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1),
                Purpose = MessagePurpose.Marketing, ListUnsubscribeUrl = unsubscribe,
            };
            db.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
        }

        var fake = new FakeSendGrid { Respond = _ => FakeSendGrid.Accepted("fakeXMessageId0000000042") };
        var adapter = Provider(fake);
        var time = new FixedTime(Noon);
        var settings = new FakeSettings();
        var adapters = new ServiceCollection().AddKeyedSingleton<IEmailProvider>(ProviderKind.SendGrid, adapter).BuildServiceProvider();
        var resolver = CrmTestData.Resolver(settings, time, new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance),
            new LoggingEmailProvider(NullLogger<LoggingEmailProvider>.Instance), new MessagingProviderOptions(), adapters);
        var sender = new MessageSender(settings, resolver,
            new RevocationService(new CustomerService(time), settings, new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance),
            CrmTestData.Usage(settings), CrmTestData.Allowance(settings), new SendOptions(), time, NullLogger<MessageSender>.Instance);
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            Assert.Equal(SendOutcome.Sent, await sender.SendAsync(db, messageId, Ct));

        var seen = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, seen.Method);
        Assert.Equal("https://api.sendgrid.com/v3/mail/send", seen.Uri.ToString());
        // The subuser's own key, as a bearer token; never on-behalf-of for a send.
        Assert.Equal("Bearer " + SendGridTenant.ApiKey, seen.Authorization);
        Assert.Null(seen.OnBehalfOf);
        var body = JsonDocument.Parse(seen.Body).RootElement;
        Assert.Equal(to, body.GetProperty("personalizations")[0].GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal(t.From, body.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal(rooftopName, body.GetProperty("from").GetProperty("name").GetString());
        // Spec 7.8: Reply-To is the rooftop's crm inbound address (InboundAddress stays the routing truth), so replies reach the CRM.
        Assert.Equal(t.ReplyTo, body.GetProperty("reply_to").GetProperty("email").GetString());
        Assert.Equal("Spring deals", body.GetProperty("subject").GetString());
        var content = body.GetProperty("content")[0];
        Assert.Equal("text/html", content.GetProperty("type").GetString());
        Assert.StartsWith("<p>Hi Pat</p>", content.GetProperty("value").GetString(), StringComparison.Ordinal);
        // RFC 8058 one-click unsubscribe, pointing at the Plan 3 /u/{token} endpoint (its POST is the one-click).
        var headers = body.GetProperty("headers");
        Assert.Equal("<" + unsubscribe + ">", headers.GetProperty(MessageService.ListUnsubscribeHeader).GetString());
        Assert.Equal(MessageService.ListUnsubscribeOneClick, headers.GetProperty(MessageService.ListUnsubscribePostHeader).GetString());
        Assert.Equal(messageId.ToString("N"), body.GetProperty("custom_args").GetProperty("dp_message_id").GetString());

        // Sent with SendGrid's X-Message-Id, metered as one email.
        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            var message = await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == messageId);
            Assert.Equal((DeliveryStatus.Sent, "fakeXMessageId0000000042", (Guid?)t.ConnectionId), (message.DeliveryStatus, message.ProviderMessageId, message.ConnectionId));
            Assert.Equal(1, await db.Set<MessageUsage>().Where(u => u.Channel == ProviderChannel.Email).SumAsync(u => u.Units));
        }
    }

    [Fact]
    public async Task Send_without_reply_to_or_name_omits_them()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var fake = new FakeSendGrid();
        var result = await Provider(fake).SendAsync(t.Context, Email() with { FromName = null, ReplyTo = null }, Ct);
        Assert.Equal("fakeXMessageId0000000001", result.ProviderMessageId);
        Assert.Null(result.Segments);
        var body = JsonDocument.Parse(Assert.Single(fake.Requests).Body).RootElement;
        Assert.False(body.TryGetProperty("reply_to", out _));
        Assert.False(body.GetProperty("from").TryGetProperty("name", out _));
        Assert.False(body.TryGetProperty("headers", out _));
    }

    [Fact]
    public async Task Eu_region_uses_eu_host()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(t.Config.GetRawText())!;
        config["region"] = JsonDocument.Parse("\"Eu\"").RootElement;
        var fake = new FakeSendGrid();
        await Provider(fake).SendAsync(t.Context with { Config = JsonSerializer.SerializeToElement(config) }, Email(), Ct);
        Assert.Equal("https://api.eu.sendgrid.com/v3/mail/send", Assert.Single(fake.Requests).Uri.ToString());
    }

    // ---------------------------------------------------------------- signature

    [Fact]
    public void Signature_valid_tampered_and_replayed()
    {
        var (key, publicKey) = FakeSendGrid.NewEventKey();
        var now = new DateTimeOffset(2026, 7, 1, 16, 0, 0, TimeSpan.Zero);
        var body = Encoding.UTF8.GetBytes("""[{"email":"pat@example.com","event":"delivered","sg_event_id":"e1","timestamp":1}]""");
        var timestamp = FakeSendGrid.Timestamp(now);
        var signature = FakeSendGrid.Sign(key, timestamp, body);

        Assert.True(SendGridSignature.IsValid(publicKey, timestamp, body, signature, now));
        // Within the window either way (clock skew).
        Assert.True(SendGridSignature.IsValid(publicKey, timestamp, body, signature, now.AddMinutes(4)));
        Assert.True(SendGridSignature.IsValid(publicKey, timestamp, body, signature, now.AddMinutes(-4)));

        // Tampered: one body byte, the timestamp, the signature, or another key.
        var tampered = (byte[])body.Clone();
        tampered[^3] ^= 1;
        Assert.False(SendGridSignature.IsValid(publicKey, timestamp, tampered, signature, now));
        Assert.False(SendGridSignature.IsValid(publicKey, FakeSendGrid.Timestamp(now.AddSeconds(1)), body, signature, now));
        Assert.False(SendGridSignature.IsValid(publicKey, timestamp, body, FakeSendGrid.Sign(key, timestamp, tampered), now));
        Assert.False(SendGridSignature.IsValid(FakeSendGrid.NewEventKey().PublicKeyBase64, timestamp, body, signature, now));
        Assert.False(SendGridSignature.IsValid(publicKey, timestamp, body, "not base64!", now));
        Assert.False(SendGridSignature.IsValid(publicKey, timestamp, body, "", now));
        Assert.False(SendGridSignature.IsValid("not a key", timestamp, body, signature, now));
        Assert.False(SendGridSignature.IsValid(publicKey, "yesterday", body, signature, now));

        // Replayed: a correctly signed request whose timestamp is 6 minutes old (or 6 minutes ahead) is refused.
        var old = FakeSendGrid.Timestamp(now.AddMinutes(-6));
        Assert.False(SendGridSignature.IsValid(publicKey, old, body, FakeSendGrid.Sign(key, old, body), now));
        var ahead = FakeSendGrid.Timestamp(now.AddMinutes(6));
        Assert.False(SendGridSignature.IsValid(publicKey, ahead, body, FakeSendGrid.Sign(key, ahead, body), now));
        Assert.Equal(TimeSpan.FromMinutes(5), SendGridSignature.ReplayWindow);
    }

    /// <summary>Fix round 1 (M4): only a P-256 key verifies; another 256-bit curve, correctly signed, is refused.</summary>
    [Fact]
    public void Signature_requires_p256()
    {
        var now = new DateTimeOffset(2026, 7, 1, 16, 0, 0, TimeSpan.Zero);
        var body = Encoding.UTF8.GetBytes("""[{"event":"delivered","sg_event_id":"e1"}]""");
        var timestamp = FakeSendGrid.Timestamp(now);
        using var brainpool = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.brainpoolP256r1);
        Assert.Equal(256, brainpool.KeySize);
        var publicKey = Convert.ToBase64String(brainpool.ExportSubjectPublicKeyInfo());
        Assert.False(SendGridSignature.IsValid(publicKey, timestamp, body, FakeSendGrid.Sign(brainpool, timestamp, body), now));
        using var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        Assert.False(SendGridSignature.IsValid(Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo()), timestamp, body,
            Convert.ToBase64String(p384.SignData(Encoding.UTF8.GetBytes(timestamp).Concat(body).ToArray(),
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence)), now));
        // The same check accepts P-256.
        var (key, p256) = FakeSendGrid.NewEventKey();
        Assert.True(SendGridSignature.IsValid(p256, timestamp, body, FakeSendGrid.Sign(key, timestamp, body), now));
    }

    /// <summary>Fix round 1 (I1): the exact method and path per list: the ASM global unsubscribe and the bounce list, address escaped.</summary>
    [Fact]
    public async Task Suppression_paths_are_pinned()
    {
        const string email = "pat+promo@example.com";
        Assert.Equal("/v3/asm/suppressions/global/pat%2Bpromo%40example.com", SendGridClient.SuppressionPath(SendGridSuppressionList.Unsubscribes, email));
        Assert.Equal("/v3/suppression/bounces/pat%2Bpromo%40example.com", SendGridClient.SuppressionPath(SendGridSuppressionList.Bounces, email));
        var fake = new FakeSendGrid();
        var client = new SendGridClient(fake.Factory);
        foreach (var list in new[] { SendGridSuppressionList.Unsubscribes, SendGridSuppressionList.Bounces })
            using (await client.DeleteSuppressionAsync(SendGridRegion.Global, "fake-parent", FakeSendGrid.Subuser, list, email, Ct)) { }
        Assert.Equal(
            ["DELETE https://api.sendgrid.com/v3/asm/suppressions/global/pat%2Bpromo%40example.com",
             "DELETE https://api.sendgrid.com/v3/suppression/bounces/pat%2Bpromo%40example.com"],
            fake.Requests.Select(r => $"{r.Method} {r.Uri.AbsoluteUri}").ToList());
        Assert.All(fake.Requests, r => Assert.Equal(FakeSendGrid.Subuser, r.OnBehalfOf));
    }

    // ---------------------------------------------------------------- classification

    [Theory]
    [InlineData(400, ProviderFailureKind.Permanent, "sendgrid-http-400")]
    [InlineData(401, ProviderFailureKind.Permanent, "sendgrid-http-401")]
    [InlineData(403, ProviderFailureKind.Permanent, "sendgrid-http-403")]
    [InlineData(413, ProviderFailureKind.Permanent, "sendgrid-http-413")]
    [InlineData(429, ProviderFailureKind.Transient, "sendgrid-http-429")]
    [InlineData(500, ProviderFailureKind.Transient, "sendgrid-http-500")]
    [InlineData(503, ProviderFailureKind.Transient, "sendgrid-http-503")]
    public async Task Http_errors_are_classified(int status, ProviderFailureKind kind, string code)
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var fake = new FakeSendGrid { Respond = _ => FakeSendGrid.Error((HttpStatusCode)status) };
        var e = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context, Email(), Ct));
        Assert.Equal((kind, code), (e.Kind, e.Code));
        Assert.DoesNotContain("fake error text", e.Message, StringComparison.Ordinal);
        Assert.Single(fake.Requests);
    }

    /// <summary>Carried rule (R3/R4/R15): once the request may have reached SendGrid, the outcome is Unknown, never Transient.</summary>
    [Fact]
    public async Task Failures_after_the_request_was_written_are_unknown()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var cases = new Func<FakeSendGrid.Seen, HttpResponseMessage>[]
        {
            _ => throw new TaskCanceledException("timeout", new TimeoutException()),
            _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset"),
            _ => throw new IOException("connection reset"),
            _ => FakeSendGrid.Accepted(null),
            _ => FakeSendGrid.Accepted("   "),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
            _ => new HttpResponseMessage(HttpStatusCode.Created),
            _ => new HttpResponseMessage(HttpStatusCode.Found),
        };
        foreach (var respond in cases)
        {
            var e = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(new FakeSendGrid { Respond = respond }).SendAsync(t.Context, Email(), Ct));
            Assert.Equal(ProviderFailureKind.Unknown, e.Kind);
            Assert.True(ProviderCall.IsUnknownOutcome(e));
        }

        // Provably not sent: name resolution or connection failures are Transient.
        foreach (var error in new[] { HttpRequestError.NameResolutionError, HttpRequestError.ConnectionError })
        {
            var e = await Assert.ThrowsAsync<ProviderSendException>(() =>
                Provider(new FakeSendGrid { Respond = _ => throw new HttpRequestException(error, "no route") }).SendAsync(t.Context, Email(), Ct));
            Assert.Equal((ProviderFailureKind.Transient, "sendgrid-connect-failed"), (e.Kind, e.Code));
        }
    }

    [Fact]
    public async Task Problems_before_the_request_send_nothing()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var fake = new FakeSendGrid();
        var badConfig = t.Context with { Config = JsonDocument.Parse("""{"subuser":"bad name/../x"}""").RootElement };
        var invalid = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(badConfig, Email(), Ct));
        Assert.Equal((ProviderFailureKind.Transient, "sendgrid-config-invalid"), (invalid.Kind, invalid.Code));
        var noSecret = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context with { SecretVersion = 99 }, Email(), Ct));
        Assert.Equal((ProviderFailureKind.Transient, "sendgrid-secret-unavailable"), (noSecret.Kind, noSecret.Code));
        // SendGrid refuses a mail without a subject: never deliverable as it stands.
        var noSubject = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context, Email(subject: " "), Ct));
        Assert.Equal((ProviderFailureKind.Permanent, "sendgrid-no-subject"), (noSubject.Kind, noSubject.Code));
        Assert.Empty(fake.Requests);
    }

    /// <summary>Spec call 2: v1 does not use the Email Activity API, so the reaper's lookup is always Unknown (never resent), with no request.</summary>
    [Fact]
    public async Task Lookup_is_always_unknown()
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var fake = new FakeSendGrid();
        var lookup = new SendLookup(Guid.NewGuid(), t.From, "pat@example.com", new byte[32], Noon.AddMinutes(-1), Noon.AddMinutes(15));
        Assert.IsType<SendLookupResult.Unknown>(await Provider(fake).LookupAsync(t.Context, lookup, Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void SendGrid_needs_its_parent_key_platform_setting() =>
        Assert.Contains(MessagingProviders.SendGridParentApiKeyKey, MessagingProviders.PlatformSettings[ProviderKind.SendGrid]);
}
