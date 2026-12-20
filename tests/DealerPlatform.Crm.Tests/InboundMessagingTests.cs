using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// Plan 3 Task 12 (user decisions U4/U5, ruling R35): inbound SMS and email replies, opt-out/opt-in keywords and phrases, possible
/// revocations (flag, staff confirm/dismiss, auto-convert), the "customer asked to stop" button, the SMS footer, delivery receipts and
/// the inbound failure store.
/// </summary>
[Collection("platform")]
public sealed class InboundMessagingTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string SignatureHeader = "X-DP-Signature";
    private const string RecipientHeader = "X-DP-Recipient";
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] Staff = ["customer.read", "lead.read", "lead.write", "lead.assign"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings(string zoneId) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = zoneId }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public DateTime Now { get; set; } = DateTime.SpecifyKind(utc, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class RecordingSms : ISmsProvider
    {
        public List<OutboundSms> Sent { get; } = [];

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            lock (Sent) Sent.Add(sms);
            return Task.FromResult(new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N")));
        }
    }

    private sealed class RecordingStopper : IEnrollmentStopper
    {
        public List<(Guid CustomerId, string Reason, bool AutoOnly)> Calls { get; } = [];

        public Task StopForCustomerAsync(PlatformDbContext db, Guid customerId, string reason, bool autoOnly, CancellationToken ct)
        {
            lock (Calls) Calls.Add((customerId, reason, autoOnly));
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingMimeExtractor : IMimeLeadExtractor
    {
        public MimeLeadExtract Extract(MimeMessage message) => throw new InvalidOperationException("extractor bug");
    }

    private sealed class ThrowingEmailHandler(Exception error) : IInboundEmailHandler
    {
        public Task HandleAsync(InboundEmail email, InboundRouteResult route, CancellationToken ct) => throw error;
    }

    /// <summary>Counts <c>dp.crm.inbound_failed</c> by "channel/reason" while alive.</summary>
    private sealed class FailureCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _counts = [];

        public FailureCounter()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "dp.crm.inbound_failed") l.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string channel = "", reason = "";
                foreach (var tag in tags)
                {
                    if (tag.Key == "channel") channel = tag.Value?.ToString() ?? "";
                    if (tag.Key == "reason") reason = tag.Value?.ToString() ?? "";
                }

                lock (_counts) _counts[channel + "/" + reason] = _counts.GetValueOrDefault(channel + "/" + reason) + value;
            });
            _listener.Start();
        }

        public long this[string key] { get { lock (_counts) return _counts.GetValueOrDefault(key); } }

        public void Dispose() => _listener.Dispose();
    }

    // ---------------------------------------------------------------- set-up

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private sealed record Store(
        Guid TenantId, Guid A, Guid B, string OurNumber, string OurEmail, Guid CustomerId, string Phone, string Email, SignedInUser User);

    private async Task<Store> StoreAsync(string[]? permissions = null, string zoneId = Eastern)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Inbound");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = "TimeZone", Value = zoneId });
            await db.SaveChangesAsync();
        }

        var ours = FictionalPhone();
        var ourEmail = $"crm-{Guid.NewGuid():N}@dealer.example";
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", ours, "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", ourEmail, "crm");
        var phone = FictionalPhone();
        var email = $"pat{Guid.NewGuid():N}@customer.example";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [email], [phone]);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? Staff, a);
        return new Store(tenantId, a, b, ours, ourEmail, customerId, phone, email, user);
    }

    private static string Sign(byte[] body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFactory.WebhookSigningKey), body));

    private static string SignEmail(string recipient, byte[] body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFactory.WebhookSigningKey), (byte[])[.. Encoding.UTF8.GetBytes(recipient + "\n"), .. body]));

    private static HttpRequestMessage Signed(string path, object payload, string? signature = "")
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (signature is not null)
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature.Length == 0 ? Sign(body) : signature);
        return request;
    }

    private Task<HttpResponseMessage> SmsAsync(Store s, string body, string? from = null, string? id = null, HttpClient? client = null) =>
        (client ?? _api.NewClient()).SendAsync(Signed("/webhooks/sms/inbound",
            new { from = from ?? s.Phone, to = s.OurNumber, body, providerMessageId = id ?? "SM" + Guid.NewGuid().ToString("N") }));

    private static async Task AcceptedAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"expected 202, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static byte[] Mime(string from, string to, string? subject, string text, string? messageId = null)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse(to));
        if (subject is not null)
            message.Subject = subject;
        message.MessageId = messageId ?? $"{Guid.NewGuid():N}@mail.customer.example";
        message.Body = new TextPart("plain") { Text = text };
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private Task<HttpResponseMessage> EmailAsync(string recipient, byte[] mime, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/email/inbound") { Content = new ByteArrayContent(mime) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        request.Headers.TryAddWithoutValidation(SignatureHeader, SignEmail(recipient, mime));
        request.Headers.TryAddWithoutValidation(RecipientHeader, recipient);
        return (client ?? _api.NewClient()).SendAsync(request);
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private Task<List<ContactConsent>> ConsentsAsync(Guid tenantId, ContactChannel channel, string point) =>
        ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().Where(c => c.Channel == channel && c.ContactPoint == point)
            .OrderBy(c => c.CapturedAt).ThenBy(c => c.CreatedAt).ToListAsync());

    private Task<List<Message>> InboundAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Inbound).OrderBy(m => m.SentAt).ToListAsync());

    private Task<List<OutboxMessage>> OutboxAsync(Guid tenantId, string routingKey) =>
        ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == routingKey).OrderBy(m => m.CreatedAt).ToListAsync());

    private Task<List<PossibleRevocation>> FlagsAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<PossibleRevocation>().AsNoTracking().OrderBy(r => r.DetectedAt).ToListAsync());

    private async Task<List<DateTime>> JobsAsync(Guid tenantId, string kind, Guid refId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", tenantId), ("@k", kind), ("@r", refId)))
        .Select(r => (DateTime)r[0]!).ToList();

    private static JsonElement Payload(OutboxMessage row) => JsonDocument.Parse(row.PayloadJson).RootElement.Clone();

    /// <summary>The push's <c>assignedUserId</c>: null when absent or JSON null.</summary>
    private static Guid? AssignedUserId(JsonElement payload) =>
        payload.TryGetProperty("assignedUserId", out var v) && v.ValueKind == JsonValueKind.String ? v.GetGuid() : null;

    private static Guid? AssignedUserId(OutboxMessage row) => AssignedUserId(Payload(row));

    private async Task SetOwnerFieldAsync(Store s, Guid owner)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        await db.Set<Customer>().Where(c => c.Id == s.CustomerId).ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerUserId, owner));
    }

    /// <summary>A text the person sent the store's customer from store A (as <c>POST /api/messages</c> stores it, already delivered).</summary>
    private async Task PersonWroteAsync(Store s, Guid person, DateTime at)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId, person);
        var conversation = new Conversation { TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, RooftopId = s.A, LastMessageAt = at };
        db.Add(conversation);
        db.Add(new Message
        {
            TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = s.OurNumber, ToAddress = s.Phone,
            Body = "Your car is ready.", DeliveryStatus = DeliveryStatus.Delivered, SentAt = at, Purpose = MessagePurpose.Conversational,
        });
        await db.SaveChangesAsync();
    }

    private async Task LeadForAsync(Store s, Guid store, LeadStatus status, Guid? assignee, DateTime? receivedAt = null)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var source = new LeadSource { TenantId = s.TenantId, Name = "Web " + Guid.NewGuid().ToString("N")[..6], Category = LeadSourceCategory.Internet };
        db.Add(source);
        db.Add(new Lead
        {
            TenantId = s.TenantId, RooftopId = store, CustomerId = s.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = status,
            ReceivedAt = receivedAt ?? DateTime.UtcNow.AddDays(-1), AssignedUserId = assignee,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string slug)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal(ErrorBase + slug, root.GetProperty("type").GetString());
    }

    /// <summary>The service graph built by hand, for tests that need a fixed clock.</summary>
    private static (InboundMessageService Inbound, RevocationService Revocations) Services(TimeProvider time, string zoneId = Eastern, IEnrollmentStopper? stopper = null)
    {
        var settings = new FakeSettings(zoneId);
        var customers = new CustomerService(time);
        stopper ??= new NoOpEnrollmentStopper();
        var revocations = new RevocationService(customers, settings, stopper, time, NullLogger<RevocationService>.Instance);
        var processor = new LeadProcessor(customers, new LeadRouter(), new EnrollmentService(time, NullLogger<EnrollmentService>.Instance), settings, time,
            NullLogger<LeadProcessor>.Instance);
        return (new InboundMessageService(customers, new LeadIntake(time), processor, revocations, stopper, time, NullLogger<InboundMessageService>.Instance), revocations);
    }

    private static MessageService Messages(TimeProvider time, string zoneId) =>
        CrmTestData.Messages(new FakeSettings(zoneId), time, new RecordingSms(), new LoggingEmailProviderStub());

    private sealed class LoggingEmailProviderStub : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) => Task.FromResult(new ProviderSendResult("e-" + Guid.NewGuid()));
    }

    /// <summary>A zone (no DST today) whose local hour now and in 30 minutes is between 10 and 17, so quiet hours never interfere.</summary>
    private static string DaytimeZone()
    {
        string[] ids =
        [
            "UTC-11", "Hawaiian Standard Time", "UTC-09", "UTC-08", "US Mountain Standard Time", "Central America Standard Time", "SA Pacific Standard Time",
            "SA Western Standard Time", "SA Eastern Standard Time", "UTC-02", "Cape Verde Standard Time", "UTC", "W. Central Africa Standard Time",
            "South Africa Standard Time", "E. Africa Standard Time", "Arabian Standard Time", "Pakistan Standard Time", "Bangladesh Standard Time",
            "SE Asia Standard Time", "Singapore Standard Time", "Tokyo Standard Time", "West Pacific Standard Time", "Central Pacific Standard Time", "UTC+12",
        ];
        var now = DateTime.UtcNow;
        return ids.First(id =>
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return TimeZoneInfo.ConvertTimeFromUtc(now, zone).Hour is >= 10 and <= 17 && TimeZoneInfo.ConvertTimeFromUtc(now.AddMinutes(30), zone).Hour is >= 10 and <= 17;
        });
    }

    private async Task RunSystemSmsAsync(Guid tenantId, OutboxMessage row, ISmsProvider sms)
    {
        var handler = new SystemSmsHandler(CrmTestData.SystemTexts(new FakeSettings(Eastern), TimeProvider.System, sms), NullLogger<SystemSmsHandler>.Instance);
        var e = new IntegrationEvent(row.Id, row.Type, row.RoutingKey, tenantId, row.RooftopId, row.CorrelationId, row.OccurredAt,
            JsonDocument.Parse(row.PayloadJson).RootElement.Clone());
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(e, db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task RunAutoConvertAsync(Guid tenantId, Guid revocationId, RevocationService revocations)
    {
        var handler = new RevocationAutoConvertJobHandler(revocations, NullLogger<RevocationAutoConvertJobHandler>.Instance);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.RevocationAutoConvertJob, revocationId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private static HttpRequestMessage WithIfMatch(HttpMethod method, string path, string? rowVersion, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (rowVersion is not null)
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + rowVersion + "\"");
        return request;
    }

    // ---------------------------------------------------------------- keywords (brief)

    [Theory]
    [InlineData("STOP")]
    [InlineData("stop")]
    [InlineData(" Stop. ")]
    [InlineData("unsubscribe!")]
    [InlineData("please stop calling")]
    public async Task Stop_keyword_variants_opt_out(string body)
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, body));

        var consents = await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone);
        if (body == "please stop calling")
        {
            // Not a keyword: a normal message (appended), no consent row; "stop" inside the text only raises a possible revocation.
            Assert.Empty(consents);
            Assert.Equal(body, Assert.Single(await InboundAsync(s.TenantId)).Body);
            var flag = Assert.Single(await FlagsAsync(s.TenantId));
            Assert.Equal(PossibleRevocationStatus.Open, flag.Status);
            Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
            return;
        }

        var optOut = Assert.Single(consents);
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.SmsKeywordSource, s.CustomerId), (optOut.Status, optOut.Source, optOut.CustomerId));
        Assert.StartsWith("sms:SM", optOut.EvidenceRef, StringComparison.Ordinal);
        Assert.Empty(await InboundAsync(s.TenantId));
        var row = Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        var confirmation = Payload(row);
        // M2 (R36): ids only; the consumer reads the number from the OptOut row.
        Assert.Equal((SystemSmsKinds.OptOutConfirmation, optOut.Id), (confirmation.GetProperty("kind").GetString(), confirmation.GetProperty("consentId").GetGuid()));
        Assert.DoesNotContain(s.Phone[2..], row.PayloadJson, StringComparison.Ordinal);
        // The customer's timeline gets a system note (no direction: never counted as contact).
        var note = await ReadAsync(s.TenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(a => a.CustomerId == s.CustomerId));
        Assert.Equal((InboundMessageService.OptOutNoteOutcome, (Direction?)null), (note.Outcome, note.Direction));
    }

    [Fact]
    public async Task Stop_from_unknown_sender_still_opts_out()
    {
        var s = await StoreAsync();
        var stranger = FictionalPhone();

        await AcceptedAsync(SmsAsync(s, "STOP", from: stranger));

        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, stranger));
        Assert.Equal((ConsentStatus.OptOut, (Guid?)null), (optOut.Status, optOut.CustomerId));
        // No lead, no customer, no message for a STOP: the keyword runs before the match.
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Equal(1, await ReadAsync(s.TenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Empty(await InboundAsync(s.TenantId));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));

        // A number shared by two customers is opted out too, attached to neither.
        var shared = FictionalPhone();
        await CrmTestData.CustomerAsync(Sql, s.TenantId, "One", "Shared", phones: [shared]);
        await CrmTestData.CustomerAsync(Sql, s.TenantId, "Two", "Shared", phones: [shared]);
        await AcceptedAsync(SmsAsync(s, "stop", from: shared));
        Assert.Null(Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, shared)).CustomerId);
    }

    [Fact]
    public async Task Start_reopts_in()
    {
        var s = await StoreAsync();
        await AcceptedAsync(SmsAsync(s, "STOP"));

        await AcceptedAsync(SmsAsync(s, "Start"));

        var rows = await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone);
        Assert.Equal([ConsentStatus.OptOut, ConsentStatus.OptIn], rows.Select(r => r.Status));
        Assert.Equal((ConsentBasis.InboundInitiated, InboundMessageService.SmsKeywordSource, s.CustomerId), (rows[1].Basis, rows[1].Source, rows[1].CustomerId));
        // START when already opted in writes nothing.
        await AcceptedAsync(SmsAsync(s, "unstop"));
        Assert.Equal(2, (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Count);
        Assert.Empty(await InboundAsync(s.TenantId));
        // Only the STOP was confirmed.
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
    }

    [Fact]
    public async Task Help_keyword_sends_canned_reply()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "HELP"));

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Empty(await InboundAsync(s.TenantId));
        var row = Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        var sms = new RecordingSms();
        await RunSystemSmsAsync(s.TenantId, row, sms);
        var sent = Assert.Single(sms.Sent);
        var rooftop = await ReadAsync(s.TenantId, db => db.Set<Rooftop>().Where(r => r.Id == s.A).Select(r => r.Name).SingleAsync());
        Assert.Equal((s.OurNumber, s.Phone), (sent.From, sent.To));
        Assert.Equal($"{rooftop}: For help, call {s.OurNumber}. Reply STOP to opt out.", sent.Body);
    }

    // ---------------------------------------------------------------- replies (brief)

    [Fact]
    public async Task Reply_appends_to_conversation_and_notifies()
    {
        var stopper = new RecordingStopper();
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(sv => sv.AddSingleton<IEnrollmentStopper>(stopper)));
        var s = await StoreAsync();
        Guid leadId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var source = new LeadSource { TenantId = s.TenantId, Name = "Web " + Guid.NewGuid().ToString("N")[..6], Category = LeadSourceCategory.Internet };
            db.Add(source);
            var lead = new Lead
            {
                TenantId = s.TenantId, RooftopId = s.A, CustomerId = s.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
                ReceivedAt = DateTime.UtcNow.AddHours(-1), AssignedUserId = s.User.UserId,
            };
            db.Add(lead);
            await db.SaveChangesAsync();
            leadId = lead.Id;
        }

        const string body = "Can I see the truck Saturday at 10?";
        await AcceptedAsync(SmsAsync(s, body, id: "SMreply1", client: api.CreateClient()));
        await AcceptedAsync(SmsAsync(s, "Also, is it red", client: api.CreateClient()));

        var messages = await InboundAsync(s.TenantId);
        Assert.Equal(2, messages.Count);
        var first = messages[0];
        Assert.Equal((body, s.Phone, s.OurNumber, "SMreply1", DeliveryStatus.Received, (MessagePurpose?)null),
            (first.Body, first.FromAddress, first.ToAddress, first.ProviderMessageId, first.DeliveryStatus, first.Purpose));
        var conversation = Assert.Single(await ReadAsync(s.TenantId, db => db.Set<Conversation>().AsNoTracking().ToListAsync()));
        Assert.Equal((s.CustomerId, ContactChannel.Sms, (Guid?)s.A), (conversation.CustomerId, conversation.Channel, conversation.RooftopId));
        Assert.All(messages, m => Assert.Equal(conversation.Id, m.ConversationId));
        Assert.NotNull(conversation.LastMessageAt);

        var events = await OutboxAsync(s.TenantId, CrmEvents.MessageReceived);
        Assert.Equal(2, events.Count);
        var e = Payload(events[0]);
        Assert.Equal((first.Id, s.CustomerId, s.A, s.User.UserId),
            (e.GetProperty("messageId").GetGuid(), e.GetProperty("customerId").GetGuid(), e.GetProperty("rooftopId").GetGuid(), e.GetProperty("assignedUserId").GetGuid()));
        Assert.Equal(s.A, events[0].RooftopId);
        // Ids only.
        Assert.All(e.EnumerateObject(), p => Assert.EndsWith("Id", p.Name, StringComparison.Ordinal));

        // Task 13 hook: automated steps stop on a customer reply.
        Assert.Equal(2, stopper.Calls.Count);
        Assert.All(stopper.Calls, c => Assert.Equal((s.CustomerId, EnrollmentStopReasons.CustomerReplied, true), c));
        // An inbound message is never a first response.
        Assert.Null(await ReadAsync(s.TenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));
        // The same provider id again (provider retry) is absorbed.
        await AcceptedAsync(SmsAsync(s, body, id: "SMreply1", client: api.CreateClient()));
        Assert.Equal(2, (await InboundAsync(s.TenantId)).Count);
        // No body or number in the logs.
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains("truck Saturday", StringComparison.Ordinal) || l.AllText.Contains(s.Phone, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- whose reply it is (CRM daily work Task 5, design 6.7)

    [Fact]
    public async Task Inbound_push_goes_to_the_last_sender_when_there_is_no_open_lead()
    {
        var s = await StoreAsync();
        var casey = await TestPeople.AddAsync(Sql, s.TenantId, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        await SetOwnerFieldAsync(s, casey); // set by nothing in the product, and ignored
        await PersonWroteAsync(s, s.User.UserId, DateTime.UtcNow.AddHours(-2));
        // A closed lead at the store and an open one at the other store do not decide.
        await LeadForAsync(s, s.A, LeadStatus.Lost, casey);
        await LeadForAsync(s, s.B, LeadStatus.Working, casey);

        await AcceptedAsync(SmsAsync(s, "Sounds good, thanks"));

        Assert.Equal(s.User.UserId, AssignedUserId(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived))));
    }

    [Fact]
    public async Task Inbound_push_goes_to_nobody_when_nobody_wrote()
    {
        var s = await StoreAsync();
        await SetOwnerFieldAsync(s, s.User.UserId);

        await AcceptedAsync(SmsAsync(s, "Sounds good, thanks"));

        var e = Payload(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived)));
        Assert.Null(AssignedUserId(e));
        Assert.Equal(s.CustomerId, e.GetProperty("customerId").GetGuid());
    }

    [Fact]
    public async Task Inbound_push_goes_to_nobody_when_the_open_lead_is_unassigned()
    {
        var s = await StoreAsync();
        var casey = await TestPeople.AddAsync(Sql, s.TenantId, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        await SetOwnerFieldAsync(s, casey);
        await LeadForAsync(s, s.A, LeadStatus.Working, casey, DateTime.UtcNow.AddDays(-3));
        await LeadForAsync(s, s.A, LeadStatus.New, null, DateTime.UtcNow.AddDays(-1));
        await PersonWroteAsync(s, s.User.UserId, DateTime.UtcNow.AddHours(-2));

        await AcceptedAsync(SmsAsync(s, "Sounds good, thanks"));

        Assert.Null(AssignedUserId(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived))));
    }

    [Fact]
    public async Task Inbound_push_from_an_unknown_sender_with_no_routing_goes_to_nobody()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: FictionalPhone()));

        var lead = await ReadAsync(s.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Null(lead.AssignedUserId);
        var e = Payload(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived)));
        Assert.Equal(lead.CustomerId, e.GetProperty("customerId").GetGuid());
        Assert.Null(AssignedUserId(e));
    }

    [Fact]
    public async Task Inbound_push_from_an_unknown_sender_goes_to_the_routed_assignee()
    {
        // Task 5 review m1: the owner is read after the new lead is routed, so the routed salesperson gets the push.
        var s = await StoreAsync();
        var casey = await TestPeople.AddAsync(Sql, s.TenantId, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, s.TenantId, casey, ["lead.read", "lead.write"], s.A);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var team = new Team { TenantId = s.TenantId, Name = "Floor " + Guid.NewGuid().ToString("N")[..8], RooftopId = s.A };
            db.Add(team);
            db.Add(new TeamMember { TenantId = s.TenantId, TeamId = team.Id, UserId = casey });
            db.Add(new LeadRoutingRule { TenantId = s.TenantId, RooftopId = s.A, Priority = 1, TeamId = team.Id, IsActive = true });
            await db.SaveChangesAsync();
        }

        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: FictionalPhone()));

        var lead = await ReadAsync(s.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(casey, lead.AssignedUserId);
        var e = Payload(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived)));
        Assert.Equal(lead.CustomerId, e.GetProperty("customerId").GetGuid());
        Assert.Equal(casey, AssignedUserId(e));
    }

    [Fact]
    public async Task Reply_from_unknown_number_creates_lead()
    {
        var s = await StoreAsync();
        var stranger = FictionalPhone();

        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: stranger));

        var lead = await ReadAsync(s.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        var source = await ReadAsync(s.TenantId, db => db.Set<LeadSource>().AsNoTracking().SingleAsync(x => x.Id == lead.LeadSourceId));
        Assert.Equal((InboundMessageService.InboundSmsSource, LeadSourceCategory.Phone), (source.Name, source.Category));
        Assert.Equal((s.A, LeadType.Sales, LeadStatus.New), (lead.RooftopId, lead.Type, lead.Status));
        Assert.NotEqual(s.CustomerId, lead.CustomerId);
        Assert.True(await ReadAsync(s.TenantId, db => db.Set<CustomerPhone>().AnyAsync(p => p.CustomerId == lead.CustomerId && p.Number == stranger)));
        var message = Assert.Single(await InboundAsync(s.TenantId));
        var conversation = await ReadAsync(s.TenantId, db => db.Set<Conversation>().AsNoTracking().SingleAsync(c => c.Id == message.ConversationId));
        Assert.Equal(lead.CustomerId, conversation.CustomerId);
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.LeadCreated));
        // The next text from that number is matched to the customer just created (no second lead).
        await AcceptedAsync(SmsAsync(s, "hello?", from: stranger));
        Assert.Equal(1, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));

        // A number two customers share: a new customer flagged PossibleDuplicate gets the lead (Review Focus 1).
        var shared = FictionalPhone();
        var one = await CrmTestData.CustomerAsync(Sql, s.TenantId, "One", "Shared", phones: [shared]);
        var two = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Two", "Shared", phones: [shared]);
        await AcceptedAsync(SmsAsync(s, "Who do I talk to about trade-ins", from: shared));
        var sharedLead = await ReadAsync(s.TenantId, db => db.Set<Lead>().AsNoTracking().OrderByDescending(l => l.ReceivedAt).FirstAsync());
        Assert.DoesNotContain(sharedLead.CustomerId, new[] { one, two, s.CustomerId });
        Assert.True(await ReadAsync(s.TenantId, db => db.Set<Customer>().Where(c => c.Id == sharedLead.CustomerId).Select(c => c.PossibleDuplicate).SingleAsync()));
    }

    [Fact]
    public async Task Delivery_status_updates_message()
    {
        var s = await StoreAsync();
        Guid sent, other;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var conversation = new Conversation { TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, RooftopId = s.A };
            db.Add(conversation);
            var m1 = new Message
            {
                TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = s.OurNumber, ToAddress = s.Phone,
                Body = "x", DeliveryStatus = DeliveryStatus.Sent, ProviderMessageId = "SMout1", SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Conversational,
            };
            var m2 = new Message
            {
                TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = s.OurNumber, ToAddress = s.Phone,
                Body = "y", DeliveryStatus = DeliveryStatus.Sent, ProviderMessageId = "SMout2", SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Conversational,
            };
            db.AddRange(m1, m2);
            await db.SaveChangesAsync();
            (sent, other) = (m1.Id, m2.Id);
        }

        async Task Status(string id, string status, string? from = null) =>
            Assert.Equal(HttpStatusCode.NoContent, (await _api.NewClient().SendAsync(Signed("/webhooks/sms/status",
                new { providerMessageId = id, status, from = from ?? s.OurNumber }))).StatusCode);
        Task<DeliveryStatus> StatusOf(Guid id) => ReadAsync(s.TenantId, db => db.Set<Message>().Where(m => m.Id == id).Select(m => m.DeliveryStatus).SingleAsync());

        await Status("SMout1", "sent");
        Assert.Equal(DeliveryStatus.Sent, await StatusOf(sent));
        await Status("SMout1", "delivered");
        Assert.Equal(DeliveryStatus.Delivered, await StatusOf(sent));
        await Status("SMout1", "failed"); // a late failure never overwrites Delivered
        Assert.Equal(DeliveryStatus.Delivered, await StatusOf(sent));
        await Status("SMout2", "undelivered");
        Assert.Equal(DeliveryStatus.Failed, await StatusOf(other));
        await Status("SMunknown", "delivered");
        // The lookup is within the tenant of our sending number only: another number (no tenant) changes nothing.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await db.Set<Message>().Where(m => m.Id == other).ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryStatus, DeliveryStatus.Sent));
        await Status("SMout2", "delivered", from: FictionalPhone());
        Assert.Equal(DeliveryStatus.Sent, await StatusOf(other));

        // Final fix wave (T4): the unsigned legacy route never touches a message sent through a provider connection.
        Guid real;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var connectionId = Assert.IsType<DealerPlatform.Crm.Messaging.Providers.ConnectionWriteResult.Ok>(await _api.Services
                .GetRequiredService<DealerPlatform.Crm.Messaging.Providers.ProviderConnectionService>()
                .CreateAsync(db, s.TenantId, null, DealerPlatform.Data.Integration.ProviderKind.Twilio, DealerPlatform.Data.Integration.ProviderChannel.Sms, null, default)).ConnectionId;
            var conversationId = await db.Set<Message>().Where(m => m.Id == sent).Select(m => m.ConversationId).SingleAsync();
            var m3 = new Message
            {
                TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = s.OurNumber, ToAddress = s.Phone,
                Body = "z", DeliveryStatus = DeliveryStatus.Sent, ProviderMessageId = "SMout3", SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Conversational,
                ConnectionId = connectionId,
            };
            db.Add(m3);
            await db.SaveChangesAsync();
            real = m3.Id;
        }
        await Status("SMout3", "delivered");
        Assert.Equal(DeliveryStatus.Sent, await StatusOf(real));
    }

    [Fact]
    public async Task Unsigned_webhook_401()
    {
        var s = await StoreAsync();
        var payload = new { from = s.Phone, to = s.OurNumber, body = "STOP", providerMessageId = "SMx" };

        var unsigned = await _api.NewClient().SendAsync(Signed("/webhooks/sms/inbound", payload, signature: null));
        await ProblemAsync(unsigned, HttpStatusCode.Unauthorized, "invalid-signature");
        var wrong = await _api.NewClient().SendAsync(Signed("/webhooks/sms/inbound", payload, signature: new string('a', 64)));
        await ProblemAsync(wrong, HttpStatusCode.Unauthorized, "invalid-signature");
        var malformed = await _api.NewClient().SendAsync(Signed("/webhooks/sms/inbound", payload, signature: "not-hex"));
        await ProblemAsync(malformed, HttpStatusCode.Unauthorized, "invalid-signature");
        var status = await _api.NewClient().SendAsync(Signed("/webhooks/sms/status", new { providerMessageId = "x", status = "delivered", from = s.OurNumber }, signature: null));
        await ProblemAsync(status, HttpStatusCode.Unauthorized, "invalid-signature");

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        // A signed request with an ambient session cookie is still public ingress (no antiforgery, no tenant from the cookie).
        await AcceptedAsync(s.User.Client.SendAsync(Signed("/webhooks/sms/inbound", payload)));
        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
    }

    [Fact]
    public async Task Wrong_tenant_address_ignored()
    {
        var s = await StoreAsync();
        var leadsNumber = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, s.TenantId, s.A, "Sms", leadsNumber, "leads");

        foreach (var to in new[] { FictionalPhone(), leadsNumber, "not-a-number" })
        {
            await AcceptedAsync(_api.NewClient().SendAsync(Signed("/webhooks/sms/inbound",
                new { from = s.Phone, to, body = "STOP", providerMessageId = "SM" + Guid.NewGuid().ToString("N") })));
        }

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Empty(await InboundAsync(s.TenantId));
        // A signed body that is not the expected JSON: 202, nothing stored.
        var junk = Encoding.UTF8.GetBytes("{not json");
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/sms/inbound") { Content = new ByteArrayContent(junk) };
        request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(junk));
        Assert.Equal(HttpStatusCode.Accepted, (await _api.NewClient().SendAsync(request)).StatusCode);
    }

    // ---------------------------------------------------------------- tiers end to end

    [Fact]
    public async Task Tier2_phrase_opts_out_with_phrase_source()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "Please stop texting me!"));

        var row = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.SmsPhraseSource), (row.Status, row.Source));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        Assert.Empty(await FlagsAsync(s.TenantId));
    }

    [Fact]
    public async Task Negated_or_question_phrase_is_flag_not_optout()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "Can you remove me?"));

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        var message = Assert.Single(await InboundAsync(s.TenantId));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((ContactChannel.Sms, s.Phone, (Guid?)s.CustomerId, message.Id, PossibleRevocationStatus.Open),
            (flag.Channel, flag.ContactPoint, flag.CustomerId, flag.MessageId, flag.Status));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flag.Id));
        var flagged = Payload(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.RevocationFlagged)));
        Assert.Equal((flag.Id, s.CustomerId, s.A),
            (flagged.GetProperty("revocationId").GetGuid(), flagged.GetProperty("customerId").GetGuid(), flagged.GetProperty("rooftopId").GetGuid()));
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));

        // A second possible revocation while one is open adds no second record.
        await AcceptedAsync(SmsAsync(s, "dont stop texting me"));
        Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.RevocationFlagged));
    }

    [Fact]
    public async Task Stop_by_saturday_is_normal_message()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "I'll stop by Saturday"));

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Empty(await FlagsAsync(s.TenantId));
        Assert.Single(await InboundAsync(s.TenantId));
    }

    [Fact]
    public async Task Repeat_stop_sends_no_second_confirmation()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "STOP", id: "SMstop1"));
        await AcceptedAsync(SmsAsync(s, "STOP", id: "SMstop1")); // provider retry: absorbed
        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        await AcceptedAsync(SmsAsync(s, "stop texting me", id: "SMstop2")); // a new message, already opted out

        Assert.Equal(2, (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Count);
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));

        // Two STOPs at once from a fresh number: still one confirmation (consent changes of a point are serialised).
        var fresh = FictionalPhone();
        await Task.WhenAll(SmsAsync(s, "STOP", from: fresh), SmsAsync(s, "QUIT", from: fresh));
        Assert.Equal(2, (await ConsentsAsync(s.TenantId, ContactChannel.Sms, fresh)).Count);
        Assert.Equal(2, (await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested)).Count);

        // The confirmation itself: exact text, from the rooftop's number, consent bypassed (the number is opted out), no Message row.
        var row = (await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested))[0];
        var sms = new RecordingSms();
        await RunSystemSmsAsync(s.TenantId, row, sms);
        var sent = Assert.Single(sms.Sent);
        var rooftop = await ReadAsync(s.TenantId, db => db.Set<Rooftop>().Where(r => r.Id == s.A).Select(r => r.Name).SingleAsync());
        Assert.Equal((s.OurNumber, s.Phone), (sent.From, sent.To));
        Assert.Equal($"{rooftop}: You're unsubscribed and will receive no more texts. Reply START to resubscribe.", sent.Body);
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Message>().CountAsync(m => m.Direction == Direction.Outbound)));
    }

    // ---------------------------------------------------------------- consent effects

    [Fact]
    public async Task Open_flag_blocks_automated_and_marketing_only()
    {
        var noon = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc); // 12:00 EDT
        const string phone = "+12125550123";
        var written = new ContactConsent
        {
            Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn, Basis = ConsentBasis.Written, EvidenceRef = "form:1",
            CapturedAt = noon.AddDays(-1), CreatedAt = noon.AddDays(-1), Source = "t",
        };
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        foreach (var purpose in Enum.GetValues<MessagePurpose>())
        {
            var open = ConsentPolicy.Check(ContactChannel.Sms, phone, purpose, noon, QuietHoursWindow.Default, [zone], [written], possibleRevocationPending: true);
            var none = ConsentPolicy.Check(ContactChannel.Sms, phone, purpose, noon, QuietHoursWindow.Default, [zone], [written]);
            Assert.IsType<ConsentDecision.Allowed>(none);
            if (purpose is MessagePurpose.Automated or MessagePurpose.Marketing)
                Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.PossibleRevocationPending), open);
            else
                Assert.IsType<ConsentDecision.Allowed>(open);
            // Email too.
            var email = ConsentPolicy.Check(ContactChannel.Email, "a@b.example", purpose, noon, QuietHoursWindow.Default, [zone], [], possibleRevocationPending: true);
            Assert.Equal(purpose is MessagePurpose.Automated or MessagePurpose.Marketing, email is ConsentDecision.Denied);
        }

        // End to end: a flagged number with a written opt-in refuses an automated queue and accepts a conversational one.
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = s.Phone, Status = ConsentStatus.OptIn,
                Basis = ConsentBasis.Written, EvidenceRef = "form:9", CapturedAt = DateTime.UtcNow.AddDays(-1), Source = "test",
            });
            await db.SaveChangesAsync();
        }

        await AcceptedAsync(SmsAsync(s, "wrong number"));
        Assert.Single(await FlagsAsync(s.TenantId));
        var service = Messages(TimeProvider.System, zoneId);
        var allowed = new HashSet<Guid> { s.A };
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var automated = await service.QueueAsync(db, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Your service is due", null),
                MessagePurpose.Automated, allowed, Ct);
            Assert.Equal((QueueOutcome.Denied, ConsentPolicy.PossibleRevocationPending), (automated.Outcome, automated.Reason));
            var chat = await service.QueueAsync(db, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Sorry about that!", null),
                MessagePurpose.Conversational, allowed, Ct);
            Assert.Equal(QueueOutcome.Queued, chat.Outcome);
        }
    }

    [Fact]
    public async Task Start_reopt_in_allows_conversational_not_marketing()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = s.Phone, Status = ConsentStatus.OptIn,
                Basis = ConsentBasis.Written, EvidenceRef = "form:7", CapturedAt = DateTime.UtcNow.AddDays(-2), Source = "test",
            });
            await db.SaveChangesAsync();
        }

        // "Yes" while opted in (written): an ordinary reply, no consent row that would outrank the written opt-in.
        await AcceptedAsync(SmsAsync(s, "Yes"));
        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal("Yes", Assert.Single(await InboundAsync(s.TenantId)).Body);

        await AcceptedAsync(SmsAsync(s, "STOP"));
        await AcceptedAsync(SmsAsync(s, "YES"));
        var latest = (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone))[^1];
        Assert.Equal((ConsentStatus.OptIn, ConsentBasis.InboundInitiated), (latest.Status, latest.Basis));

        var service = Messages(TimeProvider.System, zoneId);
        var allowed = new HashSet<Guid> { s.A };
        await using var db2 = TenantScope.Create(Sql, s.TenantId);
        Assert.Equal(QueueOutcome.Queued, (await service.QueueAsync(db2,
            new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Welcome back", null), MessagePurpose.Conversational, allowed, Ct)).Outcome);
        Assert.Equal(QueueOutcome.Queued, (await service.QueueAsync(db2,
            new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Your car is ready", null), MessagePurpose.Transactional, allowed, Ct)).Outcome);
        foreach (var purpose in new[] { MessagePurpose.Marketing, MessagePurpose.Automated })
        {
            var refused = await service.QueueAsync(db2,
                new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Big sale", null), purpose, allowed, Ct);
            Assert.Equal((QueueOutcome.Denied, ConsentPolicy.SmsRequiresWrittenConsent), (refused.Outcome, refused.Reason));
        }
    }

    [Fact]
    public async Task Automated_sms_has_reply_stop_footer()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = s.Phone, Status = ConsentStatus.OptIn,
                Basis = ConsentBasis.Written, EvidenceRef = "form:3", CapturedAt = DateTime.UtcNow.AddDays(-1), Source = "test",
            });
            await db.SaveChangesAsync();
        }

        var service = Messages(TimeProvider.System, zoneId);
        var allowed = new HashSet<Guid> { s.A };
        await using var dbq = TenantScope.Create(Sql, s.TenantId);
        async Task<string> QueuedBody(MessagePurpose purpose, string body)
        {
            var result = await service.QueueAsync(dbq, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, body, null), purpose, allowed, Ct);
            Assert.Equal(QueueOutcome.Queued, result.Outcome);
            return await dbq.Set<Message>().AsNoTracking().Where(m => m.Id == result.MessageId).Select(m => m.Body).SingleAsync();
        }

        Assert.Equal("Service is due." + MessageService.SmsStopFooter, await QueuedBody(MessagePurpose.Automated, "Service is due."));
        Assert.Equal("Sale!" + " Reply STOP to opt out.", await QueuedBody(MessagePurpose.Marketing, "Sale!"));
        Assert.Equal("Hi Pat", await QueuedBody(MessagePurpose.Conversational, "Hi Pat"));
        Assert.Equal("Car ready", await QueuedBody(MessagePurpose.Transactional, "Car ready"));

        // The 1600-character limit includes the footer.
        var fits = new string('a', TemplateRenderer.MaxSmsLength - MessageService.SmsStopFooter.Length);
        Assert.Equal(TemplateRenderer.MaxSmsLength, (await QueuedBody(MessagePurpose.Automated, fits)).Length);
        var tooLong = await service.QueueAsync(dbq, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, fits + "a", null),
            MessagePurpose.Automated, allowed, Ct);
        Assert.Equal(QueueOutcome.Invalid, tooLong.Outcome);
        Assert.Contains("footer", tooLong.Errors!["body"], StringComparison.Ordinal);
        Assert.Equal(QueueOutcome.Queued, (await service.QueueAsync(dbq, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, fits + "a", null),
            MessagePurpose.Conversational, allowed, Ct)).Outcome);
    }

    // ---------------------------------------------------------------- possible revocations

    [Fact]
    public void Business_days_skip_weekends_in_the_rooftop_zone()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        // Friday 17:00 EST → Tuesday 17:00 EST.
        Assert.Equal(new DateTime(2026, 12, 8, 22, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 12, 4, 22, 0, 0, DateTimeKind.Utc), 2, newYork));
        // Fix round 1: a start on a non-business day (Saturday, Sunday, holiday) counts from the next business day: Monday → Wednesday.
        Assert.Equal(new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 12, 5, 15, 0, 0, DateTimeKind.Utc), 2, newYork));
        Assert.Equal(new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc), 2, newYork));
        // Wednesday → Friday.
        Assert.Equal(new DateTime(2026, 12, 4, 14, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 12, 2, 14, 0, 0, DateTimeKind.Utc), 2, newYork));
        // Across the fall-back weekend: Friday 2026-10-30 17:00 EDT (21:00Z) → Tuesday 2026-11-03 17:00 EST (22:00Z): local time kept.
        Assert.Equal(new DateTime(2026, 11, 3, 22, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 10, 30, 21, 0, 0, DateTimeKind.Utc), 2, newYork));
        // The local date counts, not the UTC date: Friday 23:30 EST is Saturday 04:30Z.
        Assert.Equal(new DateTime(2026, 12, 9, 4, 30, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 12, 5, 4, 30, 0, DateTimeKind.Utc), 2, newYork));
    }

    [Fact]
    public async Task Flag_auto_converts_after_two_business_days()
    {
        var s = await StoreAsync();
        var friday = new DateTime(2026, 12, 4, 22, 0, 0, DateTimeKind.Utc); // Friday 17:00 in New York
        var time = new FixedTime(friday);
        var stopper = new RecordingStopper();
        var (inbound, revocations) = Services(time, Eastern, stopper);

        InboundResult result;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            result = await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "Can you remove me?", "SMflag1"), Ct); // a phrase flag

        var flagId = result.RevocationId!.Value;
        Assert.Equal([new DateTime(2026, 12, 8, 22, 0, 0, DateTimeKind.Utc)], await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flagId));

        time.Now = new DateTime(2026, 12, 8, 22, 0, 5, DateTimeKind.Utc);
        await RunAutoConvertAsync(s.TenantId, flagId, revocations);
        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal((ConsentStatus.OptOut, ConsentBasis.Verbal, RevocationService.AutoConvertSource, $"revocation:{flagId}", (Guid?)s.CustomerId),
            (optOut.Status, optOut.Basis, optOut.Source, optOut.EvidenceRef, optOut.CustomerId));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((PossibleRevocationStatus.AutoConverted, (Guid?)null, PossibleRevocationTrigger.Phrase), (flag.Status, flag.ResolvedBy, flag.Trigger));
        Assert.NotNull(flag.ResolvedAt);
        Assert.Contains(stopper.Calls, c => c == (s.CustomerId, EnrollmentStopReasons.OptedOut, true));

        // Idempotent: a second run converts nothing more.
        await RunAutoConvertAsync(s.TenantId, flagId, revocations);
        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));

        // A flag closed by the customer's own START before the job runs never converts (no opt-out after an explicit opt-in).
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            result = await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "who is this", "SMflag2"), Ct);
        Assert.Null(result.RevocationId); // the number has sent inbound messages before: "who is this" is not a trigger then
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            result = await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "dont stop texting me", "SMflag3"), Ct);
        var second = result.RevocationId!.Value;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "START", "SMflag4"), Ct);
        var dismissed = (await FlagsAsync(s.TenantId)).Single(f => f.Id == second);
        Assert.Equal((PossibleRevocationStatus.Dismissed, RevocationService.OptedInReason), (dismissed.Status, dismissed.DismissReason));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, second));
        await RunAutoConvertAsync(s.TenantId, second, revocations);
        Assert.Equal(ConsentStatus.OptIn, (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone))[^1].Status);
    }

    [Fact]
    public async Task Confirm_and_dismiss_flag()
    {
        var s = await StoreAsync();
        await AcceptedAsync(SmsAsync(s, "Can you remove me?"));
        var other = FictionalPhone();
        var otherCustomer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Sam", "Other", phones: [other]);
        await AcceptedAsync(SmsAsync(s, "wrong number", from: other));

        var list = await JsonAsync(await s.User.Client.GetAsync("/api/crm/possible-revocations?status=Open"), HttpStatusCode.OK);
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        var items = list.GetProperty("items").EnumerateArray().ToList();
        var first = items.Single(i => i.GetProperty("customerId").GetGuid() == s.CustomerId);
        var second = items.Single(i => i.GetProperty("customerId").GetGuid() == otherCustomer);
        Assert.Equal(("Sms", "Open", "Can you remove me?", s.A),
            (first.GetProperty("channel").GetString(), first.GetProperty("status").GetString(), first.GetProperty("message").GetString(), first.GetProperty("rooftopId").GetGuid()));
        var firstId = first.GetProperty("id").GetGuid();
        var secondId = second.GetProperty("id").GetGuid();
        await ProblemAsync(await s.User.Client.GetAsync("/api/crm/possible-revocations?status=Nope"), HttpStatusCode.BadRequest, "validation-failed");

        // Scope: a lead.assign holder at rooftop B only sees nothing and gets 404.
        var outsider = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, outsider.UserId, Staff, s.B);
        Assert.Equal(0, (await JsonAsync(await outsider.Client.GetAsync("/api/crm/possible-revocations"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        await ProblemAsync(await outsider.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{firstId}/confirm",
            first.GetProperty("rowVersion").GetString())), HttpStatusCode.NotFound, "not-found");
        // Permission: lead.assign.
        var writer = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, writer.UserId, ["lead.read", "lead.write"], s.A);
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.Client.GetAsync("/api/crm/possible-revocations")).StatusCode);

        // Confirm: If-Match required, then an OptOut with Verbal basis, staff source and revocation evidence.
        await ProblemAsync(await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{firstId}/confirm", null)),
            HttpStatusCode.PreconditionRequired, "precondition-required");
        await ProblemAsync(await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{firstId}/confirm",
            Convert.ToBase64String(new byte[8]))), HttpStatusCode.PreconditionFailed, "precondition-failed");
        var confirmed = await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{firstId}/confirm",
            first.GetProperty("rowVersion").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        Assert.NotNull(confirmed.Headers.ETag);
        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal((ConsentStatus.OptOut, ConsentBasis.Verbal, $"staff:{s.User.UserId:N}", $"revocation:{firstId}"),
            (optOut.Status, optOut.Basis, optOut.Source, optOut.EvidenceRef));
        var flag = (await FlagsAsync(s.TenantId)).Single(f => f.Id == firstId);
        Assert.Equal((PossibleRevocationStatus.Confirmed, (Guid?)s.User.UserId), (flag.Status, flag.ResolvedBy));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, firstId));
        // No longer open: 409.
        await ProblemAsync(await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{firstId}/confirm",
            confirmed.Headers.ETag!.Tag.Trim('"'))), HttpStatusCode.Conflict, "invalid-transition");

        // Dismiss: a reason is required; audited; no consent row.
        var rowVersion = second.GetProperty("rowVersion").GetString();
        await ProblemAsync(await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post, $"/api/crm/possible-revocations/{secondId}/dismiss", rowVersion, new { reason = "  " })),
            HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal(HttpStatusCode.NoContent, (await s.User.Client.SendAsync(WithIfMatch(HttpMethod.Post,
            $"/api/crm/possible-revocations/{secondId}/dismiss", rowVersion, new { reason = "Customer meant a different store" }))).StatusCode);
        var dismissed = (await FlagsAsync(s.TenantId)).Single(f => f.Id == secondId);
        Assert.Equal((PossibleRevocationStatus.Dismissed, "Customer meant a different store", (Guid?)s.User.UserId),
            (dismissed.Status, dismissed.DismissReason, dismissed.ResolvedBy));
        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, other));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, secondId));
        var audit = await ReadAsync(s.TenantId, db => db.Set<AuditLog>().AsNoTracking()
            .Where(a => a.EntityId == secondId && a.Action == AuditSettings.Update).ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal(s.User.UserId, entry.UserId);
        Assert.Contains("Dismissed", entry.AfterJson, StringComparison.Ordinal);
        Assert.Equal(1, (await JsonAsync(await s.User.Client.GetAsync("/api/crm/possible-revocations?status=Dismissed"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Customer_asked_to_stop_button_opts_out_and_closes_flag()
    {
        var s = await StoreAsync();
        await AcceptedAsync(SmsAsync(s, "wrong number"));
        var flagId = Assert.Single(await FlagsAsync(s.TenantId)).Id;

        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/opt-out", new { channel = "Sms", contactPoint = FictionalPhone() }),
            HttpStatusCode.BadRequest, "validation-failed");
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/opt-out", new { channel = "Call", contactPoint = s.Phone }),
            HttpStatusCode.BadRequest, "validation-failed");
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{Guid.NewGuid()}/opt-out", new { channel = "Sms", contactPoint = s.Phone }),
            HttpStatusCode.NotFound, "not-found");
        var reader = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, reader.UserId, ["customer.read", "lead.read"], s.A);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/opt-out",
            new { channel = "Sms", contactPoint = s.Phone })).StatusCode);

        // A raw (unformatted) number is normalised.
        var national = "(" + s.Phone[2..5] + ") " + s.Phone[5..8] + "-" + s.Phone[8..];
        var created = await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/opt-out",
            new { channel = "Sms", contactPoint = national }), HttpStatusCode.Created);
        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal(created.GetProperty("id").GetGuid(), optOut.Id);
        Assert.Equal((ConsentStatus.OptOut, ConsentBasis.Verbal, $"staff:{s.User.UserId:N}", RevocationService.StaffRequestEvidence, (Guid?)s.CustomerId),
            (optOut.Status, optOut.Basis, optOut.Source, optOut.EvidenceRef, optOut.CustomerId));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((flagId, PossibleRevocationStatus.Confirmed, (Guid?)s.User.UserId), (flag.Id, flag.Status, flag.ResolvedBy));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flagId));

        // Email works the same and never touches SMS consent.
        await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/opt-out", new { channel = "Email", contactPoint = s.Email.ToUpperInvariant() }),
            HttpStatusCode.Created);
        Assert.Equal(ConsentStatus.OptOut, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Email, s.Email)).Status);
        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
    }

    // ---------------------------------------------------------------- email replies

    [Fact]
    public async Task Email_reply_stop_in_subject_opts_out_email_only()
    {
        var s = await StoreAsync();
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = s.Phone, Status = ConsentStatus.OptIn,
                Basis = ConsentBasis.Written, EvidenceRef = "form:2", CapturedAt = DateTime.UtcNow.AddDays(-1), Source = "test",
            });
            await db.SaveChangesAsync();
        }

        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email.ToUpperInvariant(), s.OurEmail, "Re: STOP", "Thanks, but no.")));

        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Email, s.Email));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.EmailKeywordSource, (Guid?)s.CustomerId), (optOut.Status, optOut.Source, optOut.CustomerId));
        Assert.StartsWith("email:", optOut.EvidenceRef, StringComparison.Ordinal);
        // U5: SMS consent untouched; no confirmation (no email, no text); the reply is not appended.
        Assert.Equal(ConsentStatus.OptIn, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Status);
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        Assert.Empty(await InboundAsync(s.TenantId));

        // A keyword on the first non-quoted line counts too; a Tier 2 phrase in the body only flags.
        var second = $"lee{Guid.NewGuid():N}@customer.example";
        await CrmTestData.CustomerAsync(Sql, s.TenantId, "Lee", "Mail", [second]);
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(second, s.OurEmail, "Re: your quote", "\nUnsubscribe\n\nOn Mon, Dec 7, 2026 Dealer wrote:\n> hi")));
        Assert.Equal(ConsentStatus.OptOut, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Email, second)).Status);
        var third = $"kim{Guid.NewGuid():N}@customer.example";
        await CrmTestData.CustomerAsync(Sql, s.TenantId, "Kim", "Mail", [third]);
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(third, s.OurEmail, "Re: your quote", "Thanks. Please stop contacting me about this car.")));
        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Email, third));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((ContactChannel.Email, third), (flag.Channel, flag.ContactPoint));
    }

    [Fact]
    public async Task Quoted_unsubscribe_in_email_reply_does_not_opt_out()
    {
        var s = await StoreAsync();
        const string body = "Sounds good, see you Saturday.\n\nOn Mon, Dec 7, 2026 at 9:00 AM Dealer <sales@dealer.example> wrote:\n> Reply UNSUBSCRIBE to stop\n> unsubscribe\n";

        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email, s.OurEmail, "Re: Your appointment", body, "reply-1@mail.example")));

        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Email, s.Email));
        Assert.Empty(await FlagsAsync(s.TenantId));
        var message = Assert.Single(await InboundAsync(s.TenantId));
        Assert.Equal((s.Email, s.OurEmail, "Re: Your appointment", "reply-1@mail.example"), (message.FromAddress, message.ToAddress, message.Subject, message.ProviderMessageId));
        Assert.Contains("Sounds good", message.Body, StringComparison.Ordinal);
        var conversation = await ReadAsync(s.TenantId, db => db.Set<Conversation>().AsNoTracking().SingleAsync(c => c.Id == message.ConversationId));
        Assert.Equal((s.CustomerId, ContactChannel.Email, (Guid?)s.A), (conversation.CustomerId, conversation.Channel, conversation.RooftopId));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived));
        // The relay resending the same Message-Id is absorbed.
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email, s.OurEmail, "Re: Your appointment", body, "reply-1@mail.example")));
        Assert.Single(await InboundAsync(s.TenantId));

        // An unknown address: an "Inbound Email" lead.
        var stranger = $"new{Guid.NewGuid():N}@customer.example";
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(stranger, s.OurEmail, "Question", "Do you have the SUV in green?")));
        var lead = await ReadAsync(s.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(InboundMessageService.InboundEmailSource,
            await ReadAsync(s.TenantId, db => db.Set<LeadSource>().Where(x => x.Id == lead.LeadSourceId).Select(x => x.Name).SingleAsync()));
    }

    [Fact]
    public async Task Concurrent_first_messages_share_one_conversation()
    {
        var s = await StoreAsync();
        var customers = new List<(Guid Id, string Phone)>();
        for (var i = 0; i < 4; i++)
        {
            var phone = FictionalPhone();
            customers.Add((await CrmTestData.CustomerAsync(Sql, s.TenantId, "C" + i, "Race", phones: [phone]), phone));
        }

        await Task.WhenAll(customers.SelectMany(c => Enumerable.Range(0, 3).Select(n => SmsAsync(s, $"hello {n}", from: c.Phone))).Select(AcceptedAsync));
        // Nothing was diverted to the failure store (a lost race would be stored there and still answered 202).
        var diverted = _api.Logs.Entries.Where(l => l.AllText.Contains("the handler failed", StringComparison.Ordinal)).Select(l => l.AllText).ToList();
        Assert.True(diverted.Count == 0, string.Join("\n", diverted));
        Assert.Empty(await ReadAsync(s.TenantId, db => db.Set<InboundFailure>().Select(f => f.Reason).ToListAsync()));

        foreach (var (id, _) in customers)
        {
            var conversations = await ReadAsync(s.TenantId, db => db.Set<Conversation>().AsNoTracking().Where(c => c.CustomerId == id).ToListAsync());
            var conversation = Assert.Single(conversations);
            Assert.Equal(3, await ReadAsync(s.TenantId, db => db.Set<Message>().CountAsync(m => m.ConversationId == conversation.Id)));
        }

        // The database refuses a second live conversation for the same key outright.
        await using var db = TenantScope.Create(Sql, s.TenantId);
        db.Add(new Conversation { TenantId = s.TenantId, CustomerId = customers[0].Id, Channel = ContactChannel.Sms, RooftopId = s.A });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(CustomerService.IsUniqueViolation(error));
    }

    [Fact]
    public async Task Unparseable_crm_email_is_stored_as_failure_not_503()
    {
        using var counter = new FailureCounter();
        var s = await StoreAsync();
        var mime = Mime(s.Email, s.OurEmail, "Hello", "Body text");

        await using (var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(sv => sv.AddSingleton<IMimeLeadExtractor, ThrowingMimeExtractor>())))
            await AcceptedAsync(EmailAsync(s.OurEmail, mime, api.CreateClient()));

        var failure = Assert.Single(await ReadAsync(s.TenantId, db => db.Set<InboundFailure>().AsNoTracking().ToListAsync()));
        Assert.Equal((ContactChannel.Email, "parse-error"), (failure.Channel, failure.Reason));
        Assert.Equal(mime, LeadIntake.DecodePayload(failure.Raw));
        Assert.Equal(1, counter["email/parse-error"]);
        Assert.Empty(await InboundAsync(s.TenantId));

        // A deterministic handler failure is stored too (202); a transient one is 503 and stores nothing.
        await using (var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(sv => sv.AddScoped<IInboundEmailHandler>(_ => new ThrowingEmailHandler(new InvalidOperationException("bug"))))))
            await AcceptedAsync(EmailAsync(s.OurEmail, mime, api.CreateClient()));
        await using (var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(sv => sv.AddScoped<IInboundEmailHandler>(_ => new ThrowingEmailHandler(new TimeoutException("db"))))))
        {
            var transient = await EmailAsync(s.OurEmail, mime, api.CreateClient());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, transient.StatusCode);
        }

        var failures = await ReadAsync(s.TenantId, db => db.Set<InboundFailure>().AsNoTracking().OrderBy(f => f.ReceivedAt).ToListAsync());
        Assert.Equal(["parse-error", DealerPlatform.Api.Endpoints.Crm.InboundFailures.HandlerError], failures.Select(f => f.Reason));
        Assert.Equal(1, counter["email/handler-error"]);

        // No usable From: rejected as invalid-sender (real handler).
        var noFrom = Encoding.UTF8.GetBytes($"To: {s.OurEmail}\r\nSubject: hi\r\nMessage-Id: <x{Guid.NewGuid():N}@a.example>\r\n\r\nhello\r\n");
        await AcceptedAsync(EmailAsync(s.OurEmail, noFrom));
        Assert.Contains("invalid-sender", (await ReadAsync(s.TenantId, db => db.Set<InboundFailure>().Select(f => f.Reason).ToListAsync())));
        // SMS from a sender that is not a number: stored the same way.
        await AcceptedAsync(SmsAsync(s, "hi", from: "SHORTCODE!"));
        Assert.Contains(await ReadAsync(s.TenantId, db => db.Set<InboundFailure>().AsNoTracking().ToListAsync()),
            f => f.Channel == ContactChannel.Sms && f.Reason == "invalid-sender" && f.Raw.Contains("SHORTCODE!", StringComparison.Ordinal));
        Assert.Equal(1, counter["sms/invalid-sender"]);
        // dp_app may only read and insert failures.
        Assert.Equal("ReadInsert", await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'InboundFailure'"));
        Assert.Equal("ReadWrite", await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'PossibleRevocation'"));
    }

    [Fact]
    public void Inbound_failure_raw_is_capped_with_a_marker()
    {
        Assert.Equal("abc", InboundFailure.Cap("abc"));
        var capped = InboundFailure.Cap(new string('x', InboundFailure.MaxRawLength + 10));
        Assert.Equal(InboundFailure.MaxRawLength, capped.Length);
        Assert.EndsWith(InboundFailure.TruncationMarker, capped, StringComparison.Ordinal);
        var exact = new string('y', InboundFailure.MaxRawLength);
        Assert.Same(exact, InboundFailure.Cap(exact));
    }

    // ---------------------------------------------------------------- fix round 1

    private async Task WrittenOptInAsync(Store s)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        db.Add(new ContactConsent
        {
            TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = s.Phone, Status = ConsentStatus.OptIn,
            Basis = ConsentBasis.Written, EvidenceRef = "form:11", CapturedAt = DateTime.UtcNow.AddDays(-1), Source = "test",
        });
        await db.SaveChangesAsync();
    }

    /// <summary>I1 (R36): START/UNSTOP on an opted-in number writes no consent row but still dismisses the point's Open flag.</summary>
    [Fact]
    public async Task Start_dismisses_open_flag_when_already_opted_in()
    {
        var s = await StoreAsync();
        await WrittenOptInAsync(s);
        await AcceptedAsync(SmsAsync(s, "please stop calling"));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flag.Id));

        // "yes" is an ordinary reply and does not dismiss.
        await AcceptedAsync(SmsAsync(s, "yes"));
        Assert.Equal(PossibleRevocationStatus.Open, Assert.Single(await FlagsAsync(s.TenantId)).Status);

        await AcceptedAsync(SmsAsync(s, "START"));

        var closed = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((PossibleRevocationStatus.Dismissed, RevocationService.OptedInReason), (closed.Status, closed.DismissReason));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flag.Id));
        // The written opt-in is still the latest row (no inbound-initiated row outranks it).
        Assert.Equal(ConsentBasis.Written, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Basis);
    }

    private sealed class TouchingSms(Func<Task> during) : ISmsProvider
    {
        public Task? External { get; private set; }

        public async Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            External = Task.Run(during, CancellationToken.None);
            // Either it commits at once (no lock held on the conversation) or it waits for this send's commit.
            await Task.WhenAny(External, Task.Delay(500, CancellationToken.None));
            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"));
        }
    }

    /// <summary>I3: an inbound reply touching the conversation while a send is in flight never fails the send after the provider call.</summary>
    [Fact]
    public async Task Inbound_touch_during_send_does_not_fail_it()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        await WrittenOptInAsync(s);
        QueueResult queued;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            queued = await Messages(TimeProvider.System, zoneId).QueueAsync(db,
                new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "On my way", null), MessagePurpose.Conversational, new HashSet<Guid> { s.A }, Ct);
        Assert.Equal(QueueOutcome.Queued, queued.Outcome);
        var later = DateTime.UtcNow.AddMinutes(5);
        var sms = new TouchingSms(async () =>
        {
            await using var other = TenantScope.Create(Sql, s.TenantId);
            await Conversations.TouchAsync(other, queued.ConversationId!.Value, later, CancellationToken.None);
        });
        var service = CrmTestData.Messages(new FakeSettings(zoneId), TimeProvider.System, sms, new LoggingEmailProviderStub());

        var handler = new MessageQueuedHandler(service);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.MessageQueued, CrmEvents.MessageQueued, s.TenantId, null, Guid.NewGuid(), DateTime.UtcNow,
            JsonSerializer.SerializeToElement(new MessageQueuedEvent(queued.MessageId!.Value), IntegrationEvent.JsonOptions));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await handler.HandleAsync(e, db, Ct);
            await db.SaveChangesAsync(); // before the fix: DbUpdateConcurrencyException (the touch changed the RowVersion)
            await tx.CommitAsync();
        }

        await sms.External!;
        Assert.Equal(DeliveryStatus.Sent, await ReadAsync(s.TenantId, db => db.Set<Message>().Where(m => m.Id == queued.MessageId).Select(m => m.DeliveryStatus).SingleAsync()));
        var last = await ReadAsync(s.TenantId, db => db.Set<Conversation>().Where(c => c.Id == queued.ConversationId).Select(c => c.LastMessageAt).SingleAsync());
        Assert.Equal(later, last!.Value, TimeSpan.FromMilliseconds(5));
    }

    /// <summary>M2 (R36): HELP is recorded in crm.SystemSmsRequest (unique per provider message) and sent once.</summary>
    [Fact]
    public async Task Duplicate_help_webhooks_reply_once()
    {
        var s = await StoreAsync();

        await AcceptedAsync(SmsAsync(s, "HELP", id: "SMhelp1"));
        await AcceptedAsync(SmsAsync(s, "help", id: "SMhelp1"));
        await Task.WhenAll(SmsAsync(s, "HELP", id: "SMhelp2"), SmsAsync(s, "HELP", id: "SMhelp2"));

        var requests = await ReadAsync(s.TenantId, db => db.Set<SystemSmsRequest>().AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync());
        Assert.Equal(["SMhelp1", "SMhelp2"], requests.Select(r => r.ProviderMessageId).Order());
        Assert.All(requests, r => Assert.Equal((SystemSmsKinds.Help, s.Phone, (Guid?)s.A), (r.Kind, r.To, r.RooftopId)));
        var rows = await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.DoesNotContain(s.Phone[2..], r.PayloadJson, StringComparison.Ordinal));

        // A redelivered event (or a second consumer) sends nothing more: SentAt is the marker.
        var sms = new RecordingSms();
        var first = rows.Single(r => Payload(r).GetProperty("systemSmsRequestId").GetGuid() == requests.Single(q => q.ProviderMessageId == "SMhelp1").Id);
        await RunSystemSmsAsync(s.TenantId, first, sms);
        await RunSystemSmsAsync(s.TenantId, first, sms);
        Assert.Single(sms.Sent);
        Assert.NotNull(await ReadAsync(s.TenantId, db => db.Set<SystemSmsRequest>().Where(r => r.ProviderMessageId == "SMhelp1").Select(r => r.SentAt).SingleAsync()));
        Assert.Equal("ReadWrite", await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'crm' AND TableName = N'SystemSmsRequest'"));
    }

    /// <summary>U6: a single-word (or wrong-number) flag never auto-converts; it escalates to managers and stays Open.</summary>
    [Fact]
    public async Task Word_flag_escalates_and_stays_open()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        await WrittenOptInAsync(s);
        var (_, revocations) = Services(TimeProvider.System, zoneId);
        await AcceptedAsync(SmsAsync(s, "please stop calling"));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal(PossibleRevocationTrigger.Word, flag.Trigger);

        await RunAutoConvertAsync(s.TenantId, flag.Id, revocations);
        await RunAutoConvertAsync(s.TenantId, flag.Id, revocations); // idempotent: one escalation

        Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)); // only the written opt-in: no OptOut
        var escalated = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal(PossibleRevocationStatus.Open, escalated.Status);
        Assert.NotNull(escalated.EscalatedAt);
        var e = Payload(Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.RevocationEscalated)));
        Assert.Equal((flag.Id, s.CustomerId, s.A), (e.GetProperty("revocationId").GetGuid(), e.GetProperty("customerId").GetGuid(), e.GetProperty("rooftopId").GetGuid()));
        Assert.All(e.EnumerateObject(), p => Assert.EndsWith("Id", p.Name, StringComparison.Ordinal));
        // Still pausing automated sends.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(ConsentPolicy.PossibleRevocationPending, (await Messages(TimeProvider.System, zoneId).QueueAsync(db,
                new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Service due", null), MessagePurpose.Automated, new HashSet<Guid> { s.A }, Ct)).Reason);

        // A wrong-number flag escalates too; a phrase flag converts.
        var other = FictionalPhone();
        await CrmTestData.CustomerAsync(Sql, s.TenantId, "W", "Rong", phones: [other]);
        await AcceptedAsync(SmsAsync(s, "wrong number", from: other));
        var wrong = (await FlagsAsync(s.TenantId)).Single(f => f.ContactPoint == other);
        Assert.Equal(PossibleRevocationTrigger.WrongNumber, wrong.Trigger);
        await RunAutoConvertAsync(s.TenantId, wrong.Id, revocations);
        Assert.Equal(PossibleRevocationStatus.Open, (await FlagsAsync(s.TenantId)).Single(f => f.Id == wrong.Id).Status);
        Assert.Empty(await ConsentsAsync(s.TenantId, ContactChannel.Sms, other));
    }

    [Fact]
    public async Task Phrase_flag_auto_converts()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(zoneId: zoneId);
        var (_, revocations) = Services(TimeProvider.System, zoneId);
        await AcceptedAsync(SmsAsync(s, "¿Pueden quitarme? dejen de escribirme?"));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal(PossibleRevocationTrigger.Phrase, flag.Trigger);

        await RunAutoConvertAsync(s.TenantId, flag.Id, revocations);

        Assert.Equal(PossibleRevocationStatus.AutoConverted, Assert.Single(await FlagsAsync(s.TenantId)).Status);
        Assert.Equal(ConsentStatus.OptOut, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Status);
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.RevocationEscalated));
    }

    /// <summary>U6: US federal holidays (OPM, observed dates) are not business days.</summary>
    [Fact]
    public void Federal_holidays_are_not_business_days()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        // Friday 3 July 2026 17:00 EDT is the observed Independence Day: counting starts Monday → due Wednesday 8 July 17:00 EDT.
        Assert.Equal(new DateTime(2026, 7, 8, 21, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 7, 3, 21, 0, 0, DateTimeKind.Utc), 2, newYork));
        // Wednesday before Thanksgiving 2026 (26 Nov) 17:00 EST → Friday (1), Monday 30 Nov (2).
        Assert.Equal(new DateTime(2026, 11, 30, 22, 0, 0, DateTimeKind.Utc), BusinessDays.AddBusinessDays(new DateTime(2026, 11, 25, 22, 0, 0, DateTimeKind.Utc), 2, newYork));

        DateOnly[] observed2026 =
        [
            new(2026, 1, 1), new(2026, 1, 19), new(2026, 2, 16), new(2026, 5, 25), new(2026, 6, 19), new(2026, 7, 3), new(2026, 9, 7),
            new(2026, 10, 12), new(2026, 11, 11), new(2026, 11, 26), new(2026, 12, 25),
        ];
        Assert.Equal(observed2026, BusinessDays.FederalHolidays(2026));
        // Observed-date rules: Christmas 2027 is a Saturday → Friday 24 Dec; New Year 2028 is a Saturday → Friday 31 Dec 2027;
        // Juneteenth 2027 is a Saturday → Friday 18 June; Independence Day 2027 is a Sunday → Monday 5 July.
        foreach (var day in new DateOnly[] { new(2027, 12, 24), new(2027, 12, 31), new(2027, 6, 18), new(2027, 7, 5) })
            Assert.True(BusinessDays.IsFederalHoliday(day), day.ToString("O", CultureInfo.InvariantCulture));
        foreach (var day in new DateOnly[] { new(2027, 12, 25), new(2027, 7, 4), new(2026, 7, 4), new(2026, 11, 27) })
            Assert.False(BusinessDays.IsFederalHoliday(day), day.ToString("O", CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("call 312-555-0199 now", "call •••99 now")]
    [InlineData("my number is 312 555 0199.", "my number is •••99.")]
    [InlineData("code 123456 is fine", "code 123456 is fine")]
    [InlineData("1234567", "•••67")]
    [InlineData("acct 4111 1111 1111 1111 and 99", "acct •••11 and 99")]
    public void Flag_text_masks_long_digit_runs(string text, string expected) => Assert.Equal(expected, RevocationText.Display(text));

    [Fact]
    public void Flag_text_is_truncated_to_300_characters()
    {
        var shown = RevocationText.Display(new string('a', 301));
        Assert.Equal(new string('a', RevocationText.MaxLength) + RevocationText.Ellipsis, shown);
        Assert.Equal(new string('b', 300), RevocationText.Display(new string('b', 300)));
        Assert.Null(RevocationText.Display(null));
    }

    /// <summary>U7: the flagged message only (masked, truncated), only where the caller holds lead.assign, and every view audited.</summary>
    [Fact]
    public async Task Flag_text_is_masked_scoped_and_audited()
    {
        var s = await StoreAsync();
        var body = "wrong number, I am 312-555-0199 " + new string('x', 400);
        await AcceptedAsync(SmsAsync(s, body));
        await AcceptedAsync(SmsAsync(s, "a later reply in the same thread"));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));

        var list = await JsonAsync(await s.User.Client.GetAsync("/api/crm/possible-revocations"), HttpStatusCode.OK);
        var shown = Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("message").GetString()!;
        Assert.Equal(RevocationText.Display(body), shown);
        Assert.StartsWith("wrong number, I am •••99 ", shown, StringComparison.Ordinal);
        Assert.EndsWith(RevocationText.Ellipsis, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("0199", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("later reply", shown, StringComparison.Ordinal);

        var single = await s.User.Client.GetAsync($"/api/crm/possible-revocations/{flag.Id}");
        var view = await JsonAsync(single, HttpStatusCode.OK);
        Assert.Equal(shown, view.GetProperty("message").GetString());
        Assert.NotNull(single.Headers.ETag);

        var reads = await ReadAsync(s.TenantId, db => db.Set<AuditLog>().AsNoTracking()
            .Where(a => a.EntityId == flag.Id && a.Action == "Read:RevocationText").ToListAsync());
        Assert.Equal(2, reads.Count);
        Assert.All(reads, r => Assert.Equal((nameof(PossibleRevocation), (Guid?)s.User.UserId), (r.EntityType, r.UserId)));

        // Outside lead.assign scope: not listed, single view 404, and no audit row.
        var outsider = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, outsider.UserId, Staff, s.B);
        await CrmTestData.GrantAsync(Sql, s.TenantId, outsider.UserId, ["lead.read", "lead.write", "customer.read"], s.A);
        Assert.Equal(0, (await JsonAsync(await outsider.Client.GetAsync("/api/crm/possible-revocations"), HttpStatusCode.OK)).GetProperty("total").GetInt32());
        await ProblemAsync(await outsider.Client.GetAsync($"/api/crm/possible-revocations/{flag.Id}"), HttpStatusCode.NotFound, "not-found");
        Assert.Equal(2, await ReadAsync(s.TenantId, db => db.Set<AuditLog>().CountAsync(a => a.EntityId == flag.Id && a.Action == "Read:RevocationText")));
    }

    // ---------------------------------------------------------------- fix round 2

    /// <summary>
    /// NI1: phrase-level evidence after an Open word flag upgrades it to a Phrase flag (escalation cleared, the flag now points at the
    /// phrase message) and the auto-convert is rescheduled two business days from the new detection.
    /// </summary>
    [Fact]
    public async Task Phrase_evidence_upgrades_an_open_word_flag()
    {
        var s = await StoreAsync();
        var time = new FixedTime(new DateTime(2026, 12, 4, 22, 0, 0, DateTimeKind.Utc)); // Friday 17:00 New York
        var (inbound, revocations) = Services(time);

        InboundResult first;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            first = await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "please stop calling", "SMw1"), Ct);
        var flagId = first.RevocationId!.Value;
        Assert.Equal(PossibleRevocationTrigger.Word, Assert.Single(await FlagsAsync(s.TenantId)).Trigger);

        // Tuesday 17:00: the word flag escalates (stays Open, no opt-out).
        time.Now = new DateTime(2026, 12, 8, 22, 0, 0, DateTimeKind.Utc);
        await RunAutoConvertAsync(s.TenantId, flagId, revocations);
        Assert.NotNull(Assert.Single(await FlagsAsync(s.TenantId)).EscalatedAt);

        // Wednesday 10:00: a long message with a revocation phrase (a Tier 3 phrase flag on its own).
        time.Now = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var longBody = string.Join(' ', Enumerable.Repeat("the car was great and the price was fair", 4)) + " but please stop texting me";
        InboundResult second;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            second = await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, longBody, "SMw2"), Ct);

        Assert.Equal(flagId, second.RevocationId);
        var upgraded = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((PossibleRevocationTrigger.Phrase, (DateTime?)null, second.MessageId!.Value, PossibleRevocationStatus.Open),
            (upgraded.Trigger, upgraded.EscalatedAt, upgraded.MessageId, upgraded.Status));
        // Two business days from the new detection: Friday 11 December 10:00 New York.
        Assert.Equal([new DateTime(2026, 12, 11, 15, 0, 0, DateTimeKind.Utc)], await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flagId));
        Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.RevocationFlagged)); // no second "flagged" event

        // A further word-level hit changes nothing (a phrase flag is never downgraded).
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await inbound.HandleSmsAsync(db, s.A, new InboundSms(s.Phone, s.OurNumber, "wrong number", "SMw3"), Ct);
        Assert.Equal((PossibleRevocationTrigger.Phrase, second.MessageId!.Value), (Assert.Single(await FlagsAsync(s.TenantId)).Trigger, Assert.Single(await FlagsAsync(s.TenantId)).MessageId));

        time.Now = new DateTime(2026, 12, 11, 15, 0, 1, DateTimeKind.Utc);
        await RunAutoConvertAsync(s.TenantId, flagId, revocations);
        Assert.Equal(PossibleRevocationStatus.AutoConverted, Assert.Single(await FlagsAsync(s.TenantId)).Status);
        Assert.Equal(ConsentStatus.OptOut, Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Status);
    }

    // ---------------------------------------------------------------- re-opt-in after STOP (final review I2, M3)

    private static readonly string[] StaffWithConsent = [.. Staff, "customer.write"];

    [Fact]
    public async Task Staff_verbal_optin_after_stop_is_409_and_sms_stays_blocked()
    {
        var zoneId = DaytimeZone();
        var s = await StoreAsync(StaffWithConsent, zoneId);
        await AcceptedAsync(SmsAsync(s, "STOP"));

        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/consents",
            new { channel = "Sms", contactPoint = s.Phone, status = "OptIn", evidenceRef = "said yes on the phone" }), HttpStatusCode.Conflict, "opted-out");

        Assert.Equal([ConsentStatus.OptOut], (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Select(r => r.Status));
        var service = Messages(TimeProvider.System, zoneId);
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var refused = await service.QueueAsync(db,
            new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Still interested?", null), MessagePurpose.Conversational, new HashSet<Guid> { s.A }, Ct);
        Assert.Equal((QueueOutcome.Denied, ConsentPolicy.SmsNoOptIn), (refused.Outcome, refused.Reason));

        // An email opt-in for a point that was never opted out is still recorded.
        await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/consents",
            new { channel = "Email", contactPoint = s.Email, status = "OptIn" }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Manual_lead_consent_after_stop_is_skipped_with_a_note_and_the_lead_is_kept()
    {
        var s = await StoreAsync();
        await AcceptedAsync(SmsAsync(s, "STOP"));

        var created = await JsonAsync(await s.User.Client.PostAsJsonAsync("/api/leads", new
        {
            rooftopId = s.A, sourceName = "Phone-up", category = "Phone", type = "Sales",
            person = new { firstName = "Pat", lastName = "Zebulon", phone = s.Phone },
            consent = new { channel = "Sms", contactPoint = s.Phone, textShown = "Can we text you?", capturedAt = DateTime.UtcNow },
        }), HttpStatusCode.Created);
        var leadId = created.GetProperty("leadId").GetGuid();

        Assert.Equal([ConsentStatus.OptOut], (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone)).Select(r => r.Status));
        var notes = await ReadAsync(s.TenantId, db => db.Set<Activity>().AsNoTracking()
            .Where(a => a.LeadId == leadId && a.Kind == ActivityKind.Note).Select(a => a.Body).ToListAsync());
        var note = Assert.Single(notes, n => n!.Contains("opted out", StringComparison.Ordinal));
        Assert.DoesNotContain(s.Phone, note!);
    }

    [Fact]
    public async Task Written_optin_with_evidence_after_stop_is_recorded()
    {
        var s = await StoreAsync();
        await AcceptedAsync(SmsAsync(s, "STOP"));

        var customers = new CustomerService(TimeProvider.System);
        var processor = new LeadProcessor(customers, new LeadRouter(), new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance),
            new FakeSettings(Eastern), TimeProvider.System, NullLogger<LeadProcessor>.Instance);
        var form = Guid.NewGuid();
        var lead = new LeadReceived(LeadReceived.CurrentVersion, Guid.Empty, s.A, "Website", LeadSourceCategory.Internet, LeadType.Sales, null,
            new LeadPerson("Pat", "Zebulon", null, s.Phone, null), null, null, null, form,
            new LeadConsent(ContactChannel.Sms, s.Phone, "I agree to receive texts.", DateTime.UtcNow), null);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db,
                new IntakeInput(s.A, "adf", "web-form", Encoding.UTF8.GetBytes($"<adf>{Guid.NewGuid()}</adf>"), lead, null, null), IntakeOptions.Manual, Ct);
            await processor.ProcessAsync(db, accepted.Lead!, Ct);
        }

        var latest = (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone))[^1];
        Assert.Equal((ConsentStatus.OptIn, ConsentBasis.Written, $"form:{form}"), (latest.Status, latest.Basis, latest.EvidenceRef));
    }

    [Fact]
    public async Task Stop_then_start_reopts_in_even_after_a_refused_staff_optin()
    {
        var s = await StoreAsync(StaffWithConsent);
        await AcceptedAsync(SmsAsync(s, "STOP"));
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/consents",
            new { channel = "Sms", contactPoint = s.Phone, status = "OptIn" }), HttpStatusCode.Conflict, "opted-out");

        await AcceptedAsync(SmsAsync(s, "START"));
        var latest = (await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone))[^1];
        Assert.Equal((ConsentStatus.OptIn, ConsentBasis.InboundInitiated), (latest.Status, latest.Basis));

        // Once the customer opted back in, staff may record consent again.
        _api.Time.Advance(TimeSpan.FromSeconds(5));
        await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/consents",
            new { channel = "Sms", contactPoint = s.Phone, status = "OptIn" }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Consents_endpoint_optout_closes_the_open_flag_like_the_staff_opt_out()
    {
        var s = await StoreAsync(StaffWithConsent);
        await AcceptedAsync(SmsAsync(s, "wrong number"));
        var flagId = Assert.Single(await FlagsAsync(s.TenantId)).Id;
        Assert.NotEmpty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flagId));

        var created = await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/consents",
            new { channel = "Sms", contactPoint = s.Phone, status = "OptOut", evidenceRef = "call:42" }), HttpStatusCode.Created);

        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal(created.GetProperty("id").GetGuid(), optOut.Id);
        Assert.Equal((ConsentStatus.OptOut, ConsentBasis.Verbal, $"staff:{s.User.UserId:N}", "call:42"),
            (optOut.Status, optOut.Basis, optOut.Source, optOut.EvidenceRef));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((PossibleRevocationStatus.Confirmed, (Guid?)s.User.UserId), (flag.Status, flag.ResolvedBy));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.RevocationAutoConvertJob, flagId));
    }

    [Fact]
    public async Task Consents_endpoint_optout_pauses_automated_enrollment_steps()
    {
        var stopper = new RecordingStopper();
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<IEnrollmentStopper>(stopper)));
        HttpClient NewClient() => api.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        });
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inbound");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", null, [phone]);
        var user = await TestSignIn.CreateAsync(Sql, NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, StaffWithConsent, a);

        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{customerId}/consents",
            new { channel = "Sms", contactPoint = phone, status = "OptOut" }), HttpStatusCode.Created);

        Assert.Equal([(customerId, EnrollmentStopReasons.OptedOut, true)], stopper.Calls);
    }

    // ---------------------------------------------------------------- account status (Plan 5 Task 5)

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Closed)]
    public async Task Stop_is_recorded_and_confirmed_while_suspended_and_closed(TenantStatus status)
    {
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, status);

        await AcceptedAsync(SmsAsync(s, "STOP"));

        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.SmsKeywordSource, (Guid?)s.CustomerId), (optOut.Status, optOut.Source, optOut.CustomerId));
        var row = Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        Assert.Equal(optOut.Id, Payload(row).GetProperty("consentId").GetGuid());
        // The confirmation is a system text: it goes out through the provider whatever the account status.
        var sms = new RecordingSms();
        await RunSystemSmsAsync(s.TenantId, row, sms);
        var sent = Assert.Single(sms.Sent);
        Assert.Equal((s.OurNumber, s.Phone), (sent.From, sent.To));
        Assert.Empty(await InboundAsync(s.TenantId));
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Closed)]
    public async Task Unknown_stop_tier2_phrase_and_start_are_honoured_while_inactive(TenantStatus status)
    {
        // Final review C1: consent handling never depends on the account status, for a number the dealer does not know too.
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, status);
        var stranger = FictionalPhone();

        // STOP from an unknown number: recorded for the number (no customer), and confirmed.
        await AcceptedAsync(SmsAsync(s, "STOP", from: stranger));
        var stop = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, stranger));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.SmsKeywordSource, (Guid?)null), (stop.Status, stop.Source, stop.CustomerId));

        // A Tier 2 phrase from the known customer: an opt-out, confirmed.
        await AcceptedAsync(SmsAsync(s, "please stop texting me"));
        var phrase = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Sms, s.Phone));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.SmsPhraseSource, (Guid?)s.CustomerId), (phrase.Status, phrase.Source, phrase.CustomerId));

        // START from the unknown number: opted back in (an inbound-initiated opt-in), no confirmation of its own.
        await AcceptedAsync(SmsAsync(s, "START", from: stranger));
        var latest = (await ConsentsAsync(s.TenantId, ContactChannel.Sms, stranger)).Last();
        Assert.Equal((ConsentStatus.OptIn, ConsentBasis.InboundInitiated), (latest.Status, latest.Basis));

        Assert.Equal(2, (await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested)).Count);
        Assert.Empty(await InboundAsync(s.TenantId));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<LeadRawPayload>().CountAsync()));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains(stranger, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Help_is_answered_while_suspended()
    {
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Suspended);

        await AcceptedAsync(SmsAsync(s, "HELP"));

        var row = Assert.Single(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
        var sms = new RecordingSms();
        await RunSystemSmsAsync(s.TenantId, row, sms);
        var sent = Assert.Single(sms.Sent);
        Assert.Equal((s.OurNumber, s.Phone), (sent.From, sent.To));
        Assert.StartsWith($"{await ReadAsync(s.TenantId, db => db.Set<Rooftop>().Where(r => r.Id == s.A).Select(r => r.Name).SingleAsync())}: For help", sent.Body, StringComparison.Ordinal);
        Assert.Empty(await InboundAsync(s.TenantId));
    }

    [Fact]
    public async Task Suspended_reply_from_known_customer_is_stored_without_notification()
    {
        var stopper = new RecordingStopper();
        await using var api = _api.WithWebHostBuilder(b => b.ConfigureTestServices(sv => sv.AddSingleton<IEnrollmentStopper>(stopper)));
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Suspended);

        // A Tier 3 phrase too (fix round 1 ruling): the flag is recorded and automation stops as for an active dealer, but staff are not
        // notified in real time.
        const string body = "please stop calling, text me instead";
        await AcceptedAsync(SmsAsync(s, body, id: "SMquiet1", client: api.CreateClient()));
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email, s.OurEmail, "Re: the truck", "Is it still there?"), api.CreateClient()));

        var messages = await InboundAsync(s.TenantId);
        Assert.Equal(2, messages.Count);
        var text = Assert.Single(messages, m => m.ProviderMessageId == "SMquiet1");
        Assert.Equal((body, s.Phone, DeliveryStatus.Received), (text.Body, text.FromAddress, text.DeliveryStatus));
        var conversations = await ReadAsync(s.TenantId, db => db.Set<Conversation>().AsNoTracking().ToListAsync());
        Assert.Equal(2, conversations.Count);
        Assert.All(conversations, c => Assert.Equal(s.CustomerId, c.CustomerId));
        Assert.All(messages, m => Assert.Contains(conversations, c => c.Id == m.ConversationId));
        // No notification-type event at all (message received, revocation flagged, system text): the outbox is empty.
        Assert.Empty(await ReadAsync(s.TenantId, db => db.Set<OutboxMessage>().AsNoTracking().Select(m => m.RoutingKey).ToListAsync()));
        var flag = Assert.Single(await FlagsAsync(s.TenantId));
        Assert.Equal((PossibleRevocationStatus.Open, s.Phone, (Guid?)text.Id), (flag.Status, flag.ContactPoint, flag.MessageId));
        Assert.Equal(2, stopper.Calls.Count);
        Assert.All(stopper.Calls, c => Assert.Equal((s.CustomerId, EnrollmentStopReasons.CustomerReplied, true), c));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<LeadRawPayload>().CountAsync()));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));

        // A resend is absorbed as before.
        await AcceptedAsync(SmsAsync(s, body, id: "SMquiet1", client: api.CreateClient()));
        Assert.Equal(2, (await InboundAsync(s.TenantId)).Count);
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains("text me instead", StringComparison.Ordinal) || l.AllText.Contains(s.Phone, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Suspended_message_from_unknown_number_is_held_as_lead()
    {
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Suspended);
        var stranger = FictionalPhone();

        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: stranger, id: "SMheld1"));
        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: stranger, id: "SMheld1")); // provider retry

        var raw = Assert.Single(await ReadAsync(s.TenantId, db => db.Set<LeadRawPayload>().AsNoTracking().ToListAsync()));
        Assert.Equal((LeadRawPayloadStatus.Held, "sms", s.A), (raw.ProcessingStatus, raw.Format, raw.RooftopId));
        Assert.NotNull(raw.ParsedJson);
        Assert.Empty(await InboundAsync(s.TenantId));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Equal(1, await ReadAsync(s.TenantId, db => db.Set<Customer>().CountAsync())); // only the store's own: the sender's is made on release
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.LeadReceived));
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.LeadCreated));
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived));
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains("blue sedan", StringComparison.Ordinal) || l.AllText.Contains(stranger, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Closed_reply_is_dropped()
    {
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Closed);

        await AcceptedAsync(SmsAsync(s, "Can I come by Saturday?"));
        await AcceptedAsync(SmsAsync(s, "Is the blue sedan still available?", from: FictionalPhone()));
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email, s.OurEmail, "Re: the truck", "Is it still there?")));
        await AcceptedAsync(EmailAsync(s.OurEmail, Mime($"new{Guid.NewGuid():N}@customer.example", s.OurEmail, "Hello", "Do you have vans?")));

        Assert.Empty(await InboundAsync(s.TenantId));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<LeadRawPayload>().CountAsync()));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Conversation>().CountAsync()));
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Lead>().CountAsync()));
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.MessageReceived));
    }

    [Fact]
    public async Task Delivery_status_applies_while_suspended()
    {
        var s = await StoreAsync();
        Guid sent;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var conversation = new Conversation { TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, RooftopId = s.A };
            db.Add(conversation);
            var m = new Message
            {
                TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = s.OurNumber, ToAddress = s.Phone,
                Body = "x", DeliveryStatus = DeliveryStatus.Sent, ProviderMessageId = "SMsusp1", SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Conversational,
            };
            db.Add(m);
            await db.SaveChangesAsync();
            sent = m.Id;
        }
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Suspended);

        Assert.Equal(HttpStatusCode.NoContent, (await _api.NewClient().SendAsync(Signed("/webhooks/sms/status",
            new { providerMessageId = "SMsusp1", status = "delivered", from = s.OurNumber }))).StatusCode);

        Assert.Equal(DeliveryStatus.Delivered, await ReadAsync(s.TenantId, db => db.Set<Message>().Where(m => m.Id == sent).Select(m => m.DeliveryStatus).SingleAsync()));
    }

    [Fact]
    public async Task Email_opt_out_recorded_while_closed()
    {
        var s = await StoreAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Closed);

        await AcceptedAsync(EmailAsync(s.OurEmail, Mime(s.Email, s.OurEmail, "Re: STOP", "Thanks, but no.")));

        var optOut = Assert.Single(await ConsentsAsync(s.TenantId, ContactChannel.Email, s.Email));
        Assert.Equal((ConsentStatus.OptOut, InboundMessageService.EmailKeywordSource, (Guid?)s.CustomerId), (optOut.Status, optOut.Source, optOut.CustomerId));
        Assert.Empty(await InboundAsync(s.TenantId));
        Assert.Empty(await OutboxAsync(s.TenantId, CrmEvents.SystemSmsRequested));
    }
}
