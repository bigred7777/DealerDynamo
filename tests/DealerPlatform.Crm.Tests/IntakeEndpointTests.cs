using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Contacts;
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

    private static string Sign(byte[] body, string key = ApiFactory.WebhookSigningKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), body));

    private Task<HttpResponseMessage> PostEmailAsync(byte[] mime, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, EmailPath) { Content = new ByteArrayContent(mime) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        if (signature is not null)
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        return _api.NewClient().SendAsync(request);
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
        var handler = new LeadReceivedHandler(new LeadProcessor(new CustomerService(TimeProvider.System), new LeadRouter(), new FakeSettings(),
            TimeProvider.System, NullLogger<LeadProcessor>.Instance));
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

        await JsonAsync(await PostEmailAsync(mime, signature: null), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(mime, Sign(mime, "another-key-of-sufficient-length-0123456789")), HttpStatusCode.Unauthorized);
        await JsonAsync(await PostEmailAsync(mime, "not hex"), HttpStatusCode.Unauthorized);
        var tampered = mime.ToArray();
        tampered[^3] ^= 0x01;
        await JsonAsync(await PostEmailAsync(tampered, Sign(mime)), HttpStatusCode.Unauthorized);

        Assert.Empty(await RawAsync(tenantId));
    }

    [Fact]
    public async Task Email_with_adf_attachment_creates_lead()
    {
        var (tenantId, a, _, address) = await EmailAddressAsync("leads");
        var adf = Adf(UniqueEmail());
        var mime = Mime(address.ToUpperInvariant(), adf); // addresses resolve case-insensitively

        var root = await JsonAsync(await PostEmailAsync(mime, Sign(mime)), HttpStatusCode.Accepted);

        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal((root.GetProperty("rawPayloadId").GetGuid(), "adf", "adf-email"), (raw.Id, raw.Format, raw.Source));
        Assert.Equal(adf, raw.Payload); // the ADF part's bytes as received
        Assert.Equal(1, await DrainLeadReceivedAsync(tenantId));
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal((raw.Id, a), (lead.RawPayloadId!.Value, lead.RooftopId));

        // The same mail delivered twice is one lead.
        await JsonAsync(await PostEmailAsync(mime, Sign(mime)), HttpStatusCode.OK);
        Assert.Single(await RawAsync(tenantId));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase)
            || e.AllText.Contains("provider.example", StringComparison.OrdinalIgnoreCase) || e.AllText.Contains(Sign(mime), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Email_with_adf_body_creates_lead()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, adfAttachment: null, text: "\r\n  " + Adf(UniqueEmail()));

        await JsonAsync(await PostEmailAsync(mime, Sign(mime)), HttpStatusCode.Accepted);

        Assert.Equal(LeadRawPayloadStatus.Received, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        Assert.Equal(1, await ReceivedEventsAsync(tenantId));
    }

    [Fact]
    public async Task Email_without_adf_is_stored_rejected()
    {
        var (tenantId, _, _, address) = await EmailAddressAsync("leads");
        var mime = Mime(address, adfAttachment: null, text: "Call me about the blue one.");

        var root = await JsonAsync(await PostEmailAsync(mime, Sign(mime)), HttpStatusCode.UnprocessableEntity);

        Assert.Equal(AdfRejected, root.GetProperty("type").GetString());
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal(("email", "no-adf", LeadRawPayloadStatus.Rejected), (raw.Format, raw.RejectReason, raw.ProcessingStatus));
    }

    [Fact]
    public async Task Email_to_unknown_address_is_ignored()
    {
        var unrouted = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dp.crm.intake.email_unrouted") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref unrouted, value));
        listener.Start();
        var adf = Adf(UniqueEmail());
        var mime = Mime($"nobody-{Guid.NewGuid():N}@in.dealer.example", adf);

        var response = await PostEmailAsync(mime, Sign(mime));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(Interlocked.Read(ref unrouted) >= 1);
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, null);
        Assert.Equal(0, (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM crm.LeadRawPayload WHERE DedupeKey = @k",
            ("@k", LeadIntake.DedupeKey(null, Encoding.UTF8.GetBytes(adf)))))!);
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

        var request = new HttpRequestMessage(HttpMethod.Post, EmailPath) { Content = new ByteArrayContent(mime) };
        request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(mime));
        var response = await api.CreateClient().SendAsync(request);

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
}
