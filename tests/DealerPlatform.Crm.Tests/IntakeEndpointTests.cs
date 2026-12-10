using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// Plan 3 Task 8: the public intake endpoints. <c>POST /intake/adf/{token}</c> (ADF/XML per provider token) and
/// <c>POST /webhooks/email/inbound</c> (raw MIME, <c>X-DP-Signature</c>). Both find the tenant only through
/// <c>integration.usp_ResolveInbound</c>; the lead itself is processed by the Workers' <see cref="LeadReceivedHandler"/>, run here
/// in-process over the outbox rows the endpoint wrote.
/// </summary>
[Collection("platform")]
public sealed class IntakeEndpointTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string AdfRejected = "https://dealer-platform/errors/adf-rejected";
    private const string SignatureHeader = "X-DP-Signature";
    private const string RecipientHeader = "X-DP-Recipient";
    private const string EmailPath = "/webhooks/email/inbound";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private async Task<(Guid TenantId, Guid RooftopId, string Token)> TokenAsync()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Intake");
        var token = Guid.NewGuid().ToString("N"); // 32 lower-case hex: passes CK_InboundAddress_Address_Normalised for Webhook
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Webhook", token, "leads");
        return (tenantId, a, token);
    }

    private async Task<(Guid TenantId, Guid RooftopId, Guid AddressId, string Address)> EmailAddressAsync(string purpose)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Mail");
        var address = $"leads-{Guid.NewGuid():N}@in.dealer.example";
        var id = await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", address, purpose);
        return (tenantId, a, id, address);
    }

    private static string Adf(string email, string? vendor = null) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <adf><prospect>
        <vehicle interest="buy" status="new"><year>2025</year><make>Hondo</make><model>Civix</model></vehicle>
        <customer><contact><name part="first">Pat</name><name part="last">Doe</name><email>{email}</email></contact></customer>
        {(vendor is null ? "" : $"<vendor><vendorname>{vendor}</vendorname></vendor>")}
        <provider><name>AutoTrader</name></provider>
        </prospect></adf>
        """;

    private static string UniqueEmail() => $"lead{Guid.NewGuid():N}@x.example";

    private static HttpRequestMessage AdfRequest(string token, string body, string contentType = "application/xml") =>
        new(HttpMethod.Post, $"/intake/adf/{token}") { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private Task<HttpResponseMessage> PostAdfAsync(string token, string body, HttpClient? client = null) =>
        (client ?? _api.NewClient()).SendAsync(AdfRequest(token, body));

    /// <summary>The email route's signature: hex HMAC-SHA256 over UTF-8(recipient) + "\n" + body (R28).</summary>
    private static string Sign(string recipient, byte[] body, string key = ApiFactory.WebhookSigningKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), (byte[])[.. Encoding.UTF8.GetBytes(recipient + "\n"), .. body]));

    private static string SignBodyOnly(byte[] body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFactory.WebhookSigningKey), body));

    private static HttpRequestMessage EmailRequest(byte[] mime, string? recipient, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, EmailPath) { Content = new ByteArrayContent(mime) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        if (signature is not null)
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        if (recipient is not null)
            request.Headers.TryAddWithoutValidation(RecipientHeader, recipient);
        return request;
    }

    private Task<HttpResponseMessage> PostEmailAsync(byte[] mime, string? recipient, string? signature, HttpClient? client = null) =>
        (client ?? _api.NewClient()).SendAsync(EmailRequest(mime, recipient, signature));

    /// <summary>Signed for <paramref name="recipient"/> (the relay's envelope recipient).</summary>
    private Task<HttpResponseMessage> PostSignedEmailAsync(byte[] mime, string recipient) => PostEmailAsync(mime, recipient, Sign(recipient, mime));

    /// <summary>Counts <c>dp.crm.intake.email_unrouted</c> by its <c>reason</c> tag while alive.</summary>
    private sealed class UnroutedCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _byReason = [];

        public UnroutedCounter()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "dp.crm.intake.email_unrouted") l.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var reason = "";
                foreach (var tag in tags)
                    if (tag.Key == "reason") reason = tag.Value?.ToString() ?? "";
                lock (_byReason) _byReason[reason] = _byReason.GetValueOrDefault(reason) + value;
            });
            _listener.Start();
        }

        public long this[string reason] { get { lock (_byReason) return _byReason.GetValueOrDefault(reason); } }

        public void Dispose() => _listener.Dispose();
    }

    private async Task<int> RawCountByKeyAsync(byte[] raw)
    {
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, null);
        return (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM crm.LeadRawPayload WHERE DedupeKey = @k", ("@k", LeadIntake.DedupeKey(null, raw))))!;
    }

    private sealed class ThrowingAdfParser : IAdfLeadParser
    {
        public AdfParseResult Parse(Stream xml, long maxBytes) => throw new InvalidOperationException("parser bug");
    }

    private sealed class ThrowingMimeExtractor : IMimeLeadExtractor
    {
        public MimeLeadExtract Extract(MimeMessage message) => throw new NullReferenceException("extractor bug");
    }

    private static byte[] Mime(string to, string? adfAttachment = null, string? text = "Lead attached.", string? html = null)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("leads@provider.example"));
        message.To.Add(MailboxAddress.Parse("someone-else@elsewhere.example"));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = "New internet lead";
        message.MessageId = $"{Guid.NewGuid():N}@provider.example";
        var builder = new BodyBuilder { TextBody = text, HtmlBody = html };
        if (adfAttachment is not null)
            builder.Attachments.Add("lead.xml", Encoding.UTF8.GetBytes(adfAttachment), ContentType.Parse("application/xml"));
        message.Body = builder.ToMessageBody();
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<DealerPlatform.Data.PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private Task<List<LeadRawPayload>> RawAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().ToListAsync());

    private Task<int> ReceivedEventsAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<OutboxMessage>().CountAsync(m => m.RoutingKey == CrmEvents.LeadReceived));

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string>(), [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// Runs the Workers' <see cref="LeadReceivedHandler"/> over every <c>crm.lead.received</c> outbox row of the tenant, as
    /// ConsumerHost does (its transaction, the handler, save, commit). Returns how many messages it handled.
    /// </summary>
    private async Task<int> DrainLeadReceivedAsync(Guid tenantId)
    {
        var rows = await ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking()
            .Where(m => m.RoutingKey == CrmEvents.LeadReceived).ToListAsync());
        var handler = CrmTestData.LeadReceivedHandler(new LeadProcessor(new CustomerService(TimeProvider.System), new LeadRouter(),
            new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance), new FakeSettings(),
            TimeProvider.System, NullLogger<LeadProcessor>.Instance), new FakeSettings());
        foreach (var row in rows)
        {
            var envelope = new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId, row.OccurredAt,
                JsonDocument.Parse(row.PayloadJson).RootElement.Clone());
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            await handler.HandleAsync(envelope, db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        return rows.Count;
    }

    // ---------------------------------------------------------------- ADF over HTTP

    [Fact]
    public async Task Valid_adf_post_returns_202_and_creates_lead()
    {
        var (tenantId, a, token) = await TokenAsync();
        var customerEmail = UniqueEmail();

        var root = await JsonAsync(await PostAdfAsync(token, Adf(customerEmail)), HttpStatusCode.Accepted);

        var rawId = root.GetProperty("rawPayloadId").GetGuid();
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((rawId, "adf", "adf-http", LeadRawPayloadStatus.Received), (raw.Id, raw.Format, raw.Source, raw.ProcessingStatus));
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantId));
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal((rawId, a), (lead.RawPayloadId!.Value, lead.RooftopId));

        // No token, address or payload in the logs; the stored raw id and the tenant are there.
        var logs = _api.Logs.Entries;
        Assert.Contains(logs, e => e.Message.Contains(rawId.ToString(), StringComparison.Ordinal) && Equals(e.Scope("TenantId"), tenantId));
        Assert.DoesNotContain(logs, e => e.AllText.Contains(token, StringComparison.OrdinalIgnoreCase)
            || e.AllText.Contains(customerEmail, StringComparison.OrdinalIgnoreCase) || e.AllText.Contains("<adf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resent_identical_adf_returns_same_raw_id_and_no_second_lead()
    {
        var (tenantId, _, token) = await TokenAsync();
        var body = Adf(UniqueEmail());

        var first = await JsonAsync(await PostAdfAsync(token, body), HttpStatusCode.Accepted);
        var again = await JsonAsync(await PostAdfAsync(token, body), HttpStatusCode.OK);

        Assert.Equal(first.GetProperty("rawPayloadId").GetGuid(), again.GetProperty("rawPayloadId").GetGuid());
        Assert.True(again.GetProperty("duplicate").GetBoolean());
        Assert.Single(await RawAsync(tenantId));
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantId));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
    }

    [Fact]
    public async Task Unparseable_adf_is_stored_rejected_and_returns_422()
    {
        var (tenantId, _, token) = await TokenAsync();

        var response = await PostAdfAsync(token, "<adf><prospect><broken");
        var root = await JsonAsync(response, HttpStatusCode.UnprocessableEntity);

        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(AdfRejected, root.GetProperty("type").GetString());
        Assert.Equal("xml", root.GetProperty("reason").GetString());
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((root.GetProperty("rawPayloadId").GetGuid(), LeadRawPayloadStatus.Rejected, "xml"), (raw.Id, raw.ProcessingStatus, raw.RejectReason));
        Assert.Equal("<adf><prospect><broken", raw.Payload);
        Assert.Equal(0, await ReceivedEventsAsync(tenantId));

        // A doctype (XXE) is refused the same way, and stored too.
        var xxe = await JsonAsync(await PostAdfAsync(token, """<?xml version="1.0"?><!DOCTYPE adf [<!ENTITY x SYSTEM "file:///etc/passwd">]><adf>&x;</adf>"""),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal("doctype", xxe.GetProperty("reason").GetString());
        Assert.Equal(2, (await RawAsync(tenantId)).Count);
    }

    [Fact]
    public async Task Unknown_token_404()
    {
        var (tenantId, _, token) = await TokenAsync();

        await JsonAsync(await PostAdfAsync(Guid.NewGuid().ToString("N"), Adf(UniqueEmail())), HttpStatusCode.NotFound);
        await JsonAsync(await PostAdfAsync(token.ToUpperInvariant(), Adf(UniqueEmail())), HttpStatusCode.NotFound);
        await JsonAsync(await PostAdfAsync("not-a-token", Adf(UniqueEmail())), HttpStatusCode.NotFound);
        await JsonAsync(await PostAdfAsync(token + "0", Adf(UniqueEmail())), HttpStatusCode.NotFound);

        Assert.Empty(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Oversized_413()
    {
        var (tenantId, _, token) = await TokenAsync();
        var body = "<adf>" + new string('a', 1_048_576) + "</adf>";

        await JsonAsync(await PostAdfAsync(token, body), HttpStatusCode.RequestEntityTooLarge);
        // Without a Content-Length too: the body is read bounded.
        var chunked = AdfRequest(token, body);
        chunked.Headers.TransferEncodingChunked = true;
        chunked.Content!.Headers.ContentLength = null;
        await JsonAsync(await _api.NewClient().SendAsync(chunked), HttpStatusCode.RequestEntityTooLarge);

        // Exactly 1 MiB is still accepted (stored rejected: it is not ADF).
        var limit = new string('a', 1_048_576 - "<adf></adf>".Length);
        await JsonAsync(await PostAdfAsync(token, "<adf>" + limit + "</adf>"), HttpStatusCode.UnprocessableEntity);
        Assert.Single(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Rate_limited_429()
    {
        var (_, _, token) = await TokenAsync();
        var body = Adf(UniqueEmail());
        var client = _api.NewClient();

        for (var i = 0; i < 60; i++)
        {
            var response = await PostAdfAsync(token, body, client);
            Assert.True(response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK, $"request {i + 1}: {(int)response.StatusCode}");
        }

        var limited = await PostAdfAsync(token, body, client);
        await JsonAsync(limited, HttpStatusCode.TooManyRequests);
        Assert.NotNull(limited.Headers.RetryAfter);

        // The per-token bucket is the token's own: another provider token from the same IP still gets through.
        var (_, _, other) = await TokenAsync();
        await JsonAsync(await PostAdfAsync(other, Adf(UniqueEmail()), client), HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Wrong_content_type_415()
    {
        var (tenantId, _, token) = await TokenAsync();

        await JsonAsync(await _api.NewClient().SendAsync(AdfRequest(token, Adf(UniqueEmail()), "application/json")), HttpStatusCode.UnsupportedMediaType);
        await JsonAsync(await _api.NewClient().SendAsync(AdfRequest(token, Adf(UniqueEmail()), "text/xml")), HttpStatusCode.Accepted);
        Assert.Single(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Tenant_cannot_be_chosen_by_caller()
    {
        var (tenantA, rooftopA, token) = await TokenAsync();
        var (tenantB, _, _) = await CrmTestData.TenantAsync(Sql, "Other");
        // A signed-in staff user of tenant B: the client carries B's session cookie (an ambient cookie must not authenticate intake).
        var userB = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantB, _api.Time);
        userB.Client.DefaultRequestHeaders.Remove(TestSignIn.AntiforgeryHeader); // and no antiforgery token: intake is not cookie-authenticated

        var request = AdfRequest(token, Adf(UniqueEmail(), vendor: tenantB.ToString()));
        request.Headers.Add("X-Tenant-Id", tenantB.ToString());
        request.Headers.Add("X-Impersonate-Tenant", tenantB.ToString());
        request.Headers.Add("X-Rooftop-Id", Guid.NewGuid().ToString());
        var root = await JsonAsync(await userB.Client.SendAsync(request), HttpStatusCode.Accepted);

        var rawId = root.GetProperty("rawPayloadId").GetGuid();
        Assert.Equal(rawId, Assert.Single(await RawAsync(tenantA)).Id);
        Assert.Empty(await RawAsync(tenantB));
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantA));
        Assert.Equal(rooftopA, (await ReadAsync(tenantA, db => db.Set<Lead>().AsNoTracking().SingleAsync())).RooftopId);
    }

    // ---------------------------------------------------------------- email webhook

    [Fact]
    public async Task Bad_signature_401()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, Adf(UniqueEmail()));

        await JsonAsync(await PostEmailAsync(mime, address, signature: null), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(mime, address, Sign(address, mime, "another-key-of-sufficient-length-0123456789")), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(mime, address, "not hex"), HttpStatusCode.Unauthorized);
        var tampered = mime.ToArray();
        tampered[^3] ^= 0x01;
        await JsonAsync(await PostEmailAsync(tampered, address, Sign(address, mime)), HttpStatusCode.Unauthorized);
        // R28: the recipient is part of the signed message; a body-only signature, or one for another recipient, fails.
        await JsonAsync(await PostEmailAsync(mime, address, SignBodyOnly(mime)), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(mime, address, Sign("other@in.dealer.example", mime)), HttpStatusCode.Unauthorized);

        Assert.Empty(await RawAsync(tenantId));
    }

    /// <summary>Final review M1: during a key rotation the previous key still verifies; any other key does not.</summary>
    [Fact]
    public async Task Previous_signing_key_verifies_during_rotation()
    {
        const string previous = "test-only-previous-webhook-key-0123456789abcdef";
        await using var api = _api.WithWebHostBuilder(b => b.UseSetting("Crm:Webhooks:PreviousSigningKey", previous));
        var client = api.CreateClient();
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");

        var withPrevious = Mime(address, Adf(UniqueEmail()));
        Assert.Equal(HttpStatusCode.Accepted, (await PostEmailAsync(withPrevious, address, Sign(address, withPrevious, previous), client)).StatusCode);
        var withCurrent = Mime(address, Adf(UniqueEmail()));
        Assert.Equal(HttpStatusCode.Accepted, (await PostEmailAsync(withCurrent, address, Sign(address, withCurrent), client)).StatusCode);
        var withOther = Mime(address, Adf(UniqueEmail()));
        await JsonAsync(await PostEmailAsync(withOther, address, Sign(address, withOther, "another-key-of-sufficient-length-0123456789"), client),
            HttpStatusCode.Unauthorized);
        Assert.Equal(2, (await RawAsync(tenantId)).Count);

        // Without the setting, the previous key is just another wrong key.
        var after = Mime(address, Adf(UniqueEmail()));
        await JsonAsync(await PostEmailAsync(after, address, Sign(address, after, previous)), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Email_with_adf_attachment_creates_lead()
    {
        var (tenantId, a, _, address) = await EmailAddressAsync("leads");
        var adf = Adf(UniqueEmail());
        var mime = Mime(address, adf);

        var root = await JsonAsync(await PostSignedEmailAsync(mime, address.ToUpperInvariant()), HttpStatusCode.Accepted); // resolves case-insensitively

        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((root.GetProperty("rawPayloadId").GetGuid(), "adf", "adf-email"), (raw.Id, raw.Format, raw.Source));
        Assert.Equal(adf, raw.Payload); // the ADF part's bytes as received
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantId));
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal((raw.Id, a), (lead.RawPayloadId!.Value, lead.RooftopId));

        // The same mail delivered twice is one lead.
        await JsonAsync(await PostSignedEmailAsync(mime, address), HttpStatusCode.OK);
        Assert.Single(await RawAsync(tenantId));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase)
            || e.AllText.Contains("provider.example", StringComparison.OrdinalIgnoreCase) || e.AllText.Contains(Sign(address, mime), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Email_with_adf_body_creates_lead()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, adfAttachment: null, text: "\r\n  " + Adf(UniqueEmail()));

        await JsonAsync(await PostSignedEmailAsync(mime, address), HttpStatusCode.Accepted);

        Assert.Equal(LeadRawPayloadStatus.Received, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        Assert.Equal(1, await ReceivedEventsAsync(tenantId));
    }

    [Fact]
    public async Task Email_without_adf_is_stored_rejected()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, adfAttachment: null, text: "Call me about the blue one.");

        // R26: a mail relay cannot fix the content, so the stored rejection is a 202, not a 4xx that loops or bounces.
        var root = await JsonAsync(await PostSignedEmailAsync(mime, address), HttpStatusCode.Accepted);

        Assert.Equal(("rejected", "no-adf"), (root.GetProperty("status").GetString(), root.GetProperty("reason").GetString()));
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal(root.GetProperty("rawPayloadId").GetGuid(), raw.Id);
        Assert.Equal(("email", "no-adf", LeadRawPayloadStatus.Rejected), (raw.Format, raw.RejectReason, raw.ProcessingStatus));

        // A rejected ADF part is a 202 too.
        var (tenant2, _, _, address2) = await EmailAddressAsync("leads");
        var broken = Mime(address2, "<adf><prospect><broken");
        var rejected = await JsonAsync(await PostSignedEmailAsync(broken, address2), HttpStatusCode.Accepted);
        Assert.Equal(("rejected", "xml"), (rejected.GetProperty("status").GetString(), rejected.GetProperty("reason").GetString()));
        Assert.Equal(LeadRawPayloadStatus.Rejected, Assert.Single(await RawAsync(tenant2)).ProcessingStatus);
    }

    [Fact]
    public async Task Email_to_unknown_address_is_ignored()
    {
        using var unrouted = new UnroutedCounter();
        var adf = Adf(UniqueEmail());
        var nobody = $"nobody-{Guid.NewGuid():N}@in.dealer.example";
        var mime = Mime(nobody, adf);

        var response = await PostSignedEmailAsync(mime, nobody);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(unrouted["address"] >= 1);
        Assert.Equal(0, await RawCountByKeyAsync(Encoding.UTF8.GetBytes(adf)));
    }

    [Fact]
    public async Task Email_routes_on_the_envelope_recipient_not_on_headers()
    {
        var (tenantA, _, _, addressA) = await EmailAddressAsync("leads");
        var (tenantB, rooftopB, _, addressB) = await EmailAddressAsync("leads");
        // To (and Delivered-To / X-Original-To, which a sender can write too) point at A; the relay's envelope recipient is B.
        var message = MimeMessage.Load(new MemoryStream(Mime(addressA, Adf(UniqueEmail()))));
        message.Headers.Add("Delivered-To", addressA);
        message.Headers.Add("X-Original-To", addressA);
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        var mime = stream.ToArray();

        await JsonAsync(await PostSignedEmailAsync(mime, addressB), HttpStatusCode.Accepted);

        Assert.Empty(await RawAsync(tenantA));
        Assert.Single(await RawAsync(tenantB));
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantB));
        Assert.Equal(rooftopB, (await ReadAsync(tenantB, db => db.Set<Lead>().AsNoTracking().SingleAsync())).RooftopId);
    }

    [Fact]
    public async Task Email_without_exactly_one_recipient_header_400()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, Adf(UniqueEmail()));

        // Missing: the signature header is well-formed, but there is no recipient to verify it against.
        await JsonAsync(await PostEmailAsync(mime, recipient: null, Sign(address, mime)), HttpStatusCode.BadRequest);
        var twice = EmailRequest(mime, address, Sign(address, mime));
        twice.Headers.TryAddWithoutValidation(RecipientHeader, address);
        await JsonAsync(await _api.NewClient().SendAsync(twice), HttpStatusCode.BadRequest);
        await JsonAsync(await PostEmailAsync(mime, " ", Sign(" ", mime)), HttpStatusCode.BadRequest);

        Assert.Empty(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Email_to_an_address_with_unknown_purpose_stores_nothing()
    {
        using var unrouted = new UnroutedCounter();
        var (tenantId, _, _, address) = await EmailAddressAsync("SalesLeads");
        var mime = Mime(address, Adf(UniqueEmail()));

        Assert.Equal(HttpStatusCode.Accepted, (await PostSignedEmailAsync(mime, address)).StatusCode);

        Assert.Empty(await RawAsync(tenantId));
        Assert.True(unrouted["purpose"] >= 1);
        var warning = Assert.Single(_api.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Category.EndsWith("IntakeEndpoints", StringComparison.Ordinal) && e.Message.Contains("purpose", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(address, warning.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Email_rate_limited_per_ip_429()
    {
        // R29: the per-IP bucket counts failures only. 120 bad-signature posts (bad HMAC: the body is read and verified) ...
        var client = _api.NewClient();
        var mime = Encoding.UTF8.GetBytes("Subject: x\r\n\r\nbody");
        for (var i = 0; i < 120; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostEmailAsync(mime, "a@b.example", new string('a', 64), client)).StatusCode);

        // ... and the 121st is refused before anything else, even when it is correctly signed.
        var limited = await PostEmailAsync(mime, "a@b.example", Sign("a@b.example", mime), client);
        await JsonAsync(limited, HttpStatusCode.TooManyRequests);
        Assert.NotNull(limited.Headers.RetryAfter);
        // The ADF route's per-IP bucket is its own.
        var (_, _, token) = await TokenAsync();
        await JsonAsync(await PostAdfAsync(token, Adf(UniqueEmail()), client), HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Valid_signed_email_beyond_the_ip_limit_is_all_accepted()
    {
        // R29: the relay's few egress IPs carry all legitimate mail; verified posts never count against the IP.
        var client = _api.NewClient();
        var nobody = $"nobody-{Guid.NewGuid():N}@in.dealer.example";
        var mime = Encoding.UTF8.GetBytes("Subject: x\r\n\r\nbody");
        for (var i = 0; i < 130; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await PostEmailAsync(mime, nobody, Sign(nobody, mime), client)).StatusCode);
    }

    [Fact]
    public async Task Missing_signature_and_bad_recipient_count_as_failures()
    {
        var client = _api.NewClient();
        var mime = Encoding.UTF8.GetBytes("Subject: x\r\n\r\nbody");
        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostEmailAsync(mime, "a@b.example", signature: null, client)).StatusCode);
        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await PostEmailAsync(mime, "a b@x.example", Sign("a b@x.example", mime), client)).StatusCode);

        await JsonAsync(await PostEmailAsync(mime, "a@b.example", Sign("a@b.example", mime), client), HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("a b@in.example")]
    [InlineData("a\tb@in.example")]
    [InlineData("a\u007fb@in.example")]
    [InlineData("a\u0001b@in.example")]
    [InlineData("jos\u00e9@in.example")]
    [InlineData("\u0440\u043e\u0441@in.example")]
    public void Recipient_header_with_control_space_or_non_ascii_is_invalid(string recipient) =>
        Assert.False(DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.IsValidRecipient(recipient));

    [Theory]
    [InlineData("leads@in.dealer.example")]
    [InlineData("Leads+Tag@In.Dealer.Example")]
    public void Plain_ascii_recipient_is_valid(string recipient) =>
        Assert.True(DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.IsValidRecipient(recipient));

    [Fact]
    public async Task Recipient_with_space_or_non_ascii_is_400()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, Adf(UniqueEmail()));

        foreach (var bad in (string[])[address.Replace("@", " @", StringComparison.Ordinal), "\u00e9" + address])
            await JsonAsync(await PostEmailAsync(mime, bad, Sign(bad, mime)), HttpStatusCode.BadRequest);

        Assert.Empty(await RawAsync(tenantId));
    }

    /// <summary>Declares <see cref="Declared"/> bytes in Content-Length but sends only <see cref="Sent"/> bytes.</summary>
    private sealed class ShortContent(long declared, byte[] sent) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(sent).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = declared;
            return true;
        }
    }

    [Fact]
    public async Task Declared_10_MiB_with_a_small_body_never_allocates_the_declared_size()
    {
        // N1: the buffer starts at min(Content-Length, 64 KiB) and grows only with bytes actually received.
        Assert.Equal(65_536, DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.InitialBufferCapacity(10 * 1_048_576));
        Assert.Equal(65_536, DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.InitialBufferCapacity(null));
        Assert.Equal(300, DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.InitialBufferCapacity(300));

        // End to end: the body ends early; the request is refused (the HMAC does not match what arrived), quickly.
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var small = Encoding.UTF8.GetBytes("Subject: x\r\n\r\nbody");
        var request = new HttpRequestMessage(HttpMethod.Post, EmailPath) { Content = new ShortContent(10 * 1_048_576, small) };
        request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(address, small));
        request.Headers.TryAddWithoutValidation(RecipientHeader, address);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var response = await _api.NewClient().SendAsync(request);

        Assert.True((int)response.StatusCode is >= 400 and < 500, $"got {(int)response.StatusCode}");
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Empty(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Malformed_signature_header_is_rejected_before_the_body_is_read()
    {
        var (_, _, _, address) = await EmailAddressAsync("leads");
        var huge = new byte[10 * 1_048_576 + 1]; // over the email limit: reading it would answer 413

        await JsonAsync(await PostEmailAsync(huge, address, signature: null), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(huge, address, "zz" + new string('0', 62)), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(huge, address, new string('a', 63)), HttpStatusCode.Unauthorized);
        var two = EmailRequest(huge, address, new string('a', 64));
        two.Headers.TryAddWithoutValidation(SignatureHeader, new string('b', 64));
        await JsonAsync(await _api.NewClient().SendAsync(two), HttpStatusCode.Unauthorized);

        // A well-formed (if wrong) signature gets as far as the bounded read.
        await JsonAsync(await PostEmailAsync(huge, address, new string('a', 64)), HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Adf_parser_exception_is_stored_rejected_and_returns_422()
    {
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAdfLeadParser, ThrowingAdfParser>()));
        var (tenantId, _, token) = await TokenAsync();
        var body = Adf(UniqueEmail());

        var root = await JsonAsync(await api.CreateClient().SendAsync(AdfRequest(token, body)), HttpStatusCode.UnprocessableEntity);

        Assert.Equal(("parse-error", AdfRejected), (root.GetProperty("reason").GetString(), root.GetProperty("type").GetString()));
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((LeadRawPayloadStatus.Rejected, "parse-error", body), (raw.ProcessingStatus, raw.RejectReason, raw.Payload));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("parser bug", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Email_extractor_exception_is_stored_rejected_and_returns_202()
    {
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IMimeLeadExtractor, ThrowingMimeExtractor>()));
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, Adf(UniqueEmail()));

        var root = await JsonAsync(await api.CreateClient().SendAsync(EmailRequest(mime, address, Sign(address, mime))), HttpStatusCode.Accepted);

        Assert.Equal(("rejected", "parse-error"), (root.GetProperty("status").GetString(), root.GetProperty("reason").GetString()));
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal(("email", LeadRawPayloadStatus.Rejected, "parse-error"), (raw.Format, raw.ProcessingStatus, raw.RejectReason));
        Assert.Equal(mime, LeadIntake.DecodePayload(raw.Payload));
    }

    private sealed class CapturingEmailHandler : IInboundEmailHandler
    {
        public List<(InboundEmail Email, InboundRouteResult Route)> Calls { get; } = [];

        public Task HandleAsync(InboundEmail email, InboundRouteResult route, CancellationToken ct)
        {
            lock (Calls) Calls.Add((email, route));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Email_to_crm_address_is_handed_to_the_inbound_email_handler()
    {
        var capture = new CapturingEmailHandler();
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IInboundEmailHandler>(_ => capture)));
        var (tenantId, a, addressId, address) = await EmailAddressAsync("crm");
        var mime = Mime(address, adfAttachment: null, text: null, html: "<p>Hello <b>there</b></p><script>alert(1)</script>");

        var response = await api.CreateClient().SendAsync(EmailRequest(mime, address, Sign(address, mime)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var (email, route) = Assert.Single(capture.Calls);
        Assert.Equal((tenantId, a, addressId, "crm"), (route.TenantId, route.RooftopId, route.InboundAddressId, route.Purpose));
        Assert.Equal(address, route.Address);
        Assert.Equal("leads@provider.example", email.From);
        Assert.Contains(address, email.To);
        Assert.Equal("New internet lead", email.Subject);
        Assert.NotNull(email.MessageId);
        Assert.Contains("Hello", email.TextBody);
        Assert.Contains("there", email.TextBody);
        Assert.DoesNotContain("<", email.TextBody);
        Assert.DoesNotContain("alert", email.TextBody);
        Assert.Empty(await RawAsync(tenantId));
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "v6-20010db800010002")]
    [InlineData("2001:db8:1:2::1", "v6-20010db800010002")]
    public void Ipv6_clients_are_limited_by_their_64_prefix(string? ip, string expected) =>
        Assert.Equal(expected, DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.ClientIpKey(ip is null ? null : IPAddress.Parse(ip)));

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception) + " " + exception);
    }

    [Fact]
    public async Task Client_ip_never_reaches_the_rate_limiter_fail_open_log()
    {
        // Redis unreachable: the limiter fails open and warns, naming the bucket only.
        using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200,asyncTimeout=200");
        var keys = new RedisKeys("iptest");
        var log = new ListLogger<RedisRateLimiter>();
        var limiter = new RedisRateLimiter(redis, keys, log);

        Assert.True((await limiter.HitAsync(keys.Global("rl:intake:email:ip:203.0.113.77"), 1, TimeSpan.FromMinutes(1), Ct)).Allowed);
        Assert.True((await limiter.HitAsync(keys.Global("rl:intake:adf:ip:v6-20010db800010002"), 1, TimeSpan.FromMinutes(1), Ct)).Allowed);

        Assert.Equal(2, log.Lines.Count);
        Assert.All(log.Lines, l => Assert.DoesNotContain("203.0.113.77", l, StringComparison.Ordinal));
        Assert.All(log.Lines, l => Assert.DoesNotContain("20010db8", l, StringComparison.Ordinal));
    }

    [Fact]
    public void Mime_extractor_finds_adf_in_xml_part_or_body()
    {
        var adf = Adf("x@y.example");
        var attached = MimeMessage.Load(new MemoryStream(Mime("a@in.example", adf)));
        var (recipients, adfXml, text) = MimeLeadExtractor.Extract(attached);
        Assert.Equal(["someone-else@elsewhere.example", "a@in.example"], recipients);
        Assert.Equal(adf, adfXml);
        Assert.Equal("Lead attached.", text?.Trim());

        var inBody = MimeMessage.Load(new MemoryStream(Mime("a@in.example", null, text: "  <adf><prospect/></adf>")));
        Assert.Equal("<adf><prospect/></adf>", MimeLeadExtractor.Extract(inBody).AdfXml);

        var plain = MimeMessage.Load(new MemoryStream(Mime("a@in.example", null, text: "Just text <adf> later")));
        Assert.Null(MimeLeadExtractor.Extract(plain).AdfXml);
    }

    // ---------------------------------------------------------------- account status (Plan 5 Task 4)

    private async Task<List<string>> JobKindsAsync(Guid tenantId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString, "SELECT Kind FROM platform.ScheduledJob WHERE TenantId = @t", ("@t", tenantId)))
        .Select(r => (string)r[0]!).ToList();

    /// <summary>The response as compared between a refused and an unknown address: status, media type, body without per-request ids.</summary>
    private static async Task<(HttpStatusCode Status, string? MediaType, string Body)> ShapeAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length > 0)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
            node.Remove("correlationId");
            node.Remove("traceId");
            text = node.ToJsonString();
        }
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, text);
    }

    [Fact]
    public async Task Suspended_intake_stores_held_and_enqueues_nothing()
    {
        var (tenantId, _, token) = await TokenAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var body = Adf(UniqueEmail());

        // The provider gets its usual 202 once the lead is stored; a resend is the usual duplicate.
        var root = await JsonAsync(await PostAdfAsync(token, body), HttpStatusCode.Accepted);
        var again = await JsonAsync(await PostAdfAsync(token, body), HttpStatusCode.OK);
        Assert.Equal(root.GetProperty("rawPayloadId").GetGuid(), again.GetProperty("rawPayloadId").GetGuid());

        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((root.GetProperty("rawPayloadId").GetGuid(), LeadRawPayloadStatus.Held), (raw.Id, raw.ProcessingStatus));
        Assert.Equal(0, await ReceivedEventsAsync(tenantId));
        Assert.Empty(await JobKindsAsync(tenantId));
        Assert.Equal(0, await DrainLeadReceivedAsync(tenantId));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));

        // The lead email route holds the same way.
        var (mailTenant, _, _, address) = await EmailAddressAsync("leads");
        await CrmTestData.SetTenantStatusAsync(Sql, mailTenant, TenantStatus.Suspended);
        await JsonAsync(await PostSignedEmailAsync(Mime(address, Adf(UniqueEmail())), address), HttpStatusCode.Accepted);
        Assert.Equal(LeadRawPayloadStatus.Held, Assert.Single(await RawAsync(mailTenant)).ProcessingStatus);
        Assert.Equal(0, await ReceivedEventsAsync(mailTenant));
        Assert.Empty(await JobKindsAsync(mailTenant));
    }

    [Fact]
    public async Task Closed_intake_answers_like_unknown_address()
    {
        // ADF over HTTP: the closed tenant's token answers exactly like a token that does not exist.
        var (tenantId, _, token) = await TokenAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Closed);
        var closed = await ShapeAsync(await PostAdfAsync(token, Adf(UniqueEmail())));
        var unknown = await ShapeAsync(await PostAdfAsync(Guid.NewGuid().ToString("N"), Adf(UniqueEmail())));
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal(unknown, closed);
        Assert.Empty(await RawAsync(tenantId));

        // Lead email: the same 202 with no body as an unknown recipient, nothing stored.
        using var unrouted = new UnroutedCounter();
        var (mailTenant, _, _, address) = await EmailAddressAsync("leads");
        await CrmTestData.SetTenantStatusAsync(Sql, mailTenant, TenantStatus.Closed);
        var closedMail = await ShapeAsync(await PostSignedEmailAsync(Mime(address, Adf(UniqueEmail())), address));
        var nobody = $"nobody-{Guid.NewGuid():N}@in.dealer.example";
        var unknownMail = await ShapeAsync(await PostSignedEmailAsync(Mime(nobody, Adf(UniqueEmail())), nobody));
        Assert.Equal(HttpStatusCode.Accepted, unknownMail.Status);
        Assert.Equal(unknownMail, closedMail);
        Assert.Empty(await RawAsync(mailTenant));
        Assert.True(unrouted["closed"] >= 1);
        Assert.Equal(0, await ReceivedEventsAsync(mailTenant));
    }
}
