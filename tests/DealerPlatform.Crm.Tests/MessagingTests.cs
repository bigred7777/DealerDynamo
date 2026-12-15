using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using SendGateReasons = DealerPlatform.Crm.Messaging.Providers.SendGateReasons;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 11: message templates, the consent policy (R32, R33) and outbound email/SMS.</summary>
[Collection("platform")]
public sealed class MessagingTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string ValidationFailed = ErrorBase + "validation-failed";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] LeadWrite = ["customer.read", "lead.read", "lead.write"];
    private static readonly string[] Configure = ["crm.configure"];

    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private ApiFactory? _factory;

    private ApiFactory Api => _factory ??= new ApiFactory(platform)
    {
        ConfigureServices = services => services.AddSingleton<IKeyEncryptionKeyProvider>(_kek),
    };

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_factory is not null)
            await _factory.DisposeAsync();
    }

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings(Dictionary<string, string>? tenant = null, Dictionary<Guid, Dictionary<string, string>>? rooftops = null)
        : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(Snapshot(tenant, rooftops));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private static TenantSettingsSnapshot Snapshot(Dictionary<string, string>? tenant = null, Dictionary<Guid, Dictionary<string, string>>? rooftops = null) =>
        new(TenantStatus.Active, tenant ?? [], [], (rooftops ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value));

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
            Sent.Add(sms);
            return Task.FromResult(new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N")));
        }
    }

    private sealed class RecordingEmail : IEmailProvider
    {
        public List<OutboundEmail> Sent { get; } = [];

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
        {
            Sent.Add(email);
            return Task.FromResult(new ProviderSendResult("email-" + Guid.NewGuid().ToString("N")));
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A Windows zone id (no DST today) whose local hour, now and 30 minutes from now, satisfies <paramref name="hourOk"/>: lets API
    /// tests (real clock) be inside or outside the default 08:00-21:00 window whenever they run.
    /// </summary>
    private static string ZoneWhere(Func<int, bool> hourOk)
    {
        string[] ids =
        [
            "UTC-11", "Hawaiian Standard Time", "UTC-09", "UTC-08", "US Mountain Standard Time", "Central America Standard Time",
            "SA Pacific Standard Time", "SA Western Standard Time", "SA Eastern Standard Time", "UTC-02", "Cape Verde Standard Time", "UTC",
            "W. Central Africa Standard Time", "South Africa Standard Time", "E. Africa Standard Time", "Arabian Standard Time",
            "Pakistan Standard Time", "Bangladesh Standard Time", "SE Asia Standard Time", "Singapore Standard Time", "Tokyo Standard Time",
            "West Pacific Standard Time", "Central Pacific Standard Time", "UTC+12",
        ];
        var now = DateTime.UtcNow;
        foreach (var id in ids)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            if (hourOk(TimeZoneInfo.ConvertTimeFromUtc(now, zone).Hour) && hourOk(TimeZoneInfo.ConvertTimeFromUtc(now.AddMinutes(30), zone).Hour))
                return id;
        }

        throw new InvalidOperationException("No zone fits.");
    }

    private static string DaytimeZone() => ZoneWhere(h => h is >= 10 and <= 17);

    private static string NightZone() => ZoneWhere(h => h is >= 1 and <= 5);

    /// <summary>A fictional (+1 555) number: the time-zone mapper answers Etc/Unknown, so only the rooftop's zone counts.</summary>
    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private sealed record Store(SignedInUser User, Guid TenantId, Guid A, Guid B, Guid CustomerId, string Phone, string Email);

    /// <summary>A tenant whose rooftop A has <paramref name="zoneId"/>, crm sender addresses (unless <paramref name="senders"/> is false), and a customer.</summary>
    private async Task<Store> StoreAsync(string zoneId, bool senders = true, string[]? permissions = null, Dictionary<string, string>? settings = null)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Msg");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = "TimeZone", Value = zoneId });
            foreach (var (key, value) in settings ?? [])
                db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = key, Value = value });
            await db.SaveChangesAsync();
        }

        if (senders)
            await SendersAsync(tenantId, a);
        var phone = FictionalPhone();
        var email = $"pat{Guid.NewGuid():N}@customer.example";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [email], [phone]);
        var user = await TestSignIn.CreateAsync(Sql, Api.NewClient, tenantId, Api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? LeadWrite, a);
        return new Store(user, tenantId, a, b, customerId, phone, email);
    }

    private async Task SendersAsync(Guid tenantId, Guid rooftopId)
    {
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Sms", FictionalPhone(), InboundPurposesCrm);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", InboundPurposesCrm);
    }

    private const string InboundPurposesCrm = "crm";

    private async Task ConsentAsync(Guid tenantId, Guid customerId, ContactChannel channel, string point, ConsentStatus status, DateTime at,
        ConsentBasis basis = ConsentBasis.Verbal, string? evidence = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = channel, ContactPoint = point, Status = status, Source = "test",
            CapturedAt = at, Basis = basis, EvidenceRef = evidence,
        });
        await db.SaveChangesAsync();
    }

    private static ContactConsent Row(ContactChannel channel, string point, ConsentStatus status, DateTime at, ConsentBasis basis = ConsentBasis.Verbal,
        string? evidence = null) =>
        new() { Channel = channel, ContactPoint = point, Status = status, CapturedAt = at, CreatedAt = at, Basis = basis, EvidenceRef = evidence, Source = "t" };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private static MessageService Service(ITenantSettingsCache settings, TimeProvider time, ISmsProvider? sms = null, IEmailProvider? email = null,
        ILoggerFactory? logs = null) =>
        CrmTestData.Messages(settings, time, sms ?? new RecordingSms(), email ?? new RecordingEmail(), logs: logs);

    /// <summary>Runs the consumer as ConsumerHost does: one transaction, handler, save, commit.</summary>
    private async Task HandleQueuedAsync(Guid tenantId, Guid messageId, MessageService service, Action<PlatformDbContext>? onDb = null)
    {
        var handler = new MessageQueuedHandler(service);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.MessageQueued, CrmEvents.MessageQueued, tenantId, null, Guid.NewGuid(), DateTime.UtcNow,
            JsonSerializer.SerializeToElement(new MessageQueuedEvent(messageId), IntegrationEvent.JsonOptions));
        await using var db = TenantScope.Create(Sql, tenantId);
        onDb?.Invoke(db);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(e, db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task RunSendJobAsync(Guid tenantId, Guid messageId, MessageService service)
    {
        var handler = new MessageSendJobHandler(service);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.MessageSendJob, messageId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<Guid> QueueSmsAsync(Store s, string body = "Hi there")
    {
        var queued = await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body }), HttpStatusCode.Accepted);
        return queued.GetProperty("messageId").GetGuid();
    }

    private Task<Message> MessageAsync(Guid tenantId, Guid id) =>
        ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == id));

    private async Task<List<DateTime>> JobsAsync(Guid tenantId, string kind, Guid refId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", tenantId), ("@k", kind), ("@r", refId)))
        .Select(r => (DateTime)r[0]!).ToList();

    // ---------------------------------------------------------------- templates

    [Fact]
    public async Task Unknown_merge_field_rejected_on_save()
    {
        Assert.Equal(["customer.ssn", "Foo Bar"], TemplateRenderer.Validate("Hi {{customer.firstName}} {{ customer.ssn }} {{Foo Bar}} {{rooftop.name}}"));
        Assert.Empty(TemplateRenderer.Validate("{{customer.firstName}} {{customer.lastName}} {{salesperson.name}} {{salesperson.email}} {{rooftop.name}} "
            + "{{rooftop.phone}} {{vehicle.year}} {{vehicle.make}} {{vehicle.model}} {{appointment.start}}"));

        var s = await StoreAsync(DaytimeZone(), permissions: Configure);
        var bad = await ProblemAsync(await s.User.Client.PostAsJsonAsync("/api/crm/templates",
            new { name = "Bad", channel = "Sms", rooftopId = s.A, body = "Hi {{customer.ssn}}" }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Contains("customer.ssn", bad.GetProperty("errors").GetProperty("body").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync("/api/crm/templates",
            new { name = "Bad subject", channel = "Email", rooftopId = s.A, subject = "{{x.y}}", body = "ok" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync("/api/crm/templates",
            new { name = "Long", channel = "Sms", rooftopId = s.A, body = new string('a', TemplateRenderer.MaxSmsLength + 1) }), HttpStatusCode.BadRequest, ValidationFailed);
        // A rooftop outside crm.configure scope is 404.
        await ProblemAsync(await s.User.Client.PostAsJsonAsync("/api/crm/templates",
            new { name = "Elsewhere", channel = "Sms", rooftopId = s.B, body = "Hi" }), HttpStatusCode.NotFound, ErrorBase + "not-found");

        var created = await JsonAsync(await s.User.Client.PostAsJsonAsync("/api/crm/templates",
            new { name = "Welcome", channel = "Sms", rooftopId = s.A, body = new string('a', TemplateRenderer.MaxSmsLength - 30) + " {{customer.firstName}}" }),
            HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var get = await s.User.Client.GetAsync($"/api/crm/templates/{id}");
        var view = await JsonAsync(get, HttpStatusCode.OK);
        Assert.Equal("Welcome", view.GetProperty("name").GetString());

        // Update keeps the same rules and needs If-Match.
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/templates/{id}")
        {
            Content = JsonContent.Create(new { name = "Welcome", body = "Hi {{vehicle.vin}}" }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.Tag);
        await ProblemAsync(await s.User.Client.SendAsync(put), HttpStatusCode.BadRequest, ValidationFailed);
        var noMatch = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/templates/{id}") { Content = JsonContent.Create(new { name = "W", body = "x" }) };
        await ProblemAsync(await s.User.Client.SendAsync(noMatch), HttpStatusCode.PreconditionRequired, ErrorBase + "precondition-required");

        var list = await JsonAsync(await s.User.Client.GetAsync("/api/crm/templates?channel=Sms"), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
    }

    [Fact]
    public void Render_html_encodes_for_email()
    {
        var data = new MergeData(CustomerFirstName: "<b>Pat</b> & Co", SalespersonName: "Sam", VehicleYear: 2026, VehicleMake: "Hondo",
            AppointmentStartLocal: new DateTime(2026, 11, 1, 21, 30, 0));
        const string text = "Hi {{customer.firstName}}{{customer.lastName}}, {{ salesperson.name }} here about the {{vehicle.year}} {{vehicle.make}} "
            + "{{vehicle.model}}. See you {{appointment.start}}.";

        Assert.Equal("Hi &lt;b&gt;Pat&lt;/b&gt; &amp; Co, Sam here about the 2026 Hondo . See you Sun Nov 1 9:30 PM.",
            TemplateRenderer.Render(text, data, htmlEncode: true));
        Assert.Equal("Hi <b>Pat</b> & Co, Sam here about the 2026 Hondo . See you Sun Nov 1 9:30 PM.",
            TemplateRenderer.Render(text, data, htmlEncode: false));
        // Single pass: a value that looks like a merge field is not expanded again; the template's own markup is kept.
        Assert.Equal("<p>{{rooftop.name}}</p>",
            TemplateRenderer.Render("<p>{{customer.firstName}}</p>", new MergeData(CustomerFirstName: "{{rooftop.name}}"), htmlEncode: true));
        Assert.Equal("", TemplateRenderer.Render("{{rooftop.phone}}", new MergeData(), htmlEncode: true));
    }

    // ---------------------------------------------------------------- consent policy

    private static readonly QuietHoursWindow Default = QuietHoursWindow.Default;

    private static ConsentDecision Check(ContactChannel channel, string point, MessagePurpose purpose, DateTime nowUtc, params ContactConsent[] history) =>
        ConsentPolicy.Check(channel, point, purpose, nowUtc, Default, [Eastern], history);

    [Fact]
    public async Task Sms_refused_without_optin()
    {
        var noon = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc); // 12:00 EDT
        const string phone = "+12125550123";
        foreach (var purpose in Enum.GetValues<MessagePurpose>())
        {
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn), Check(ContactChannel.Sms, phone, purpose, noon));
            // Consent for another number, or by email, does not count.
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn), Check(ContactChannel.Sms, phone, purpose, noon,
                Row(ContactChannel.Sms, "+12125550199", ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.Written, "form:1"),
                Row(ContactChannel.Email, phone, ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.Written, "form:1")));
        }

        // R32: a verbal or inbound-initiated opt-in is enough for transactional and conversational texts only.
        var verbal = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.Verbal);
        var inbound = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.InboundInitiated, "sms:1");
        var writtenNoEvidence = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.Written);
        var written = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, noon.AddDays(-1), ConsentBasis.Written, "form:42");
        foreach (var basis in new[] { verbal, inbound, writtenNoEvidence, written })
        {
            Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Sms, phone, MessagePurpose.Transactional, noon, basis));
            Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Sms, phone, MessagePurpose.Conversational, noon, basis));
        }

        foreach (var purpose in new[] { MessagePurpose.Automated, MessagePurpose.Marketing })
        {
            foreach (var weak in new[] { verbal, inbound, writtenNoEvidence })
                Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsRequiresWrittenConsent), Check(ContactChannel.Sms, phone, purpose, noon, weak));
            Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Sms, phone, purpose, noon, written));
            // A later verbal opt-in is now the latest row: it does not inherit the earlier written evidence.
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsRequiresWrittenConsent), Check(ContactChannel.Sms, phone, purpose, noon,
                written, Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, noon.AddHours(-1), ConsentBasis.Verbal)));
        }

        // Through the API: 409 with the reason; nothing is queued.
        var s = await StoreAsync(DaytimeZone());
        var problem = await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi" }), HttpStatusCode.Conflict, ErrorBase + "sms-no-optin");
        Assert.Equal("sms-no-optin", problem.GetProperty("reason").GetString());
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Message>().CountAsync()));

        // A reformatted number is normalised before the consent lookup.
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-5));
        var national = $"({s.Phone[2..5]}) {s.Phone[5..8]}-{s.Phone[8..]}";
        var queued = await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Sms", contactPoint = national, rooftopId = s.A, body = "Hi" }), HttpStatusCode.Accepted);
        var message = await MessageAsync(s.TenantId, queued.GetProperty("messageId").GetGuid());
        Assert.Equal((Direction.Outbound, DeliveryStatus.Queued, s.Phone, MessagePurpose.Conversational),
            (message.Direction, message.DeliveryStatus, message.ToAddress, message.Purpose));
        var outbox = await ReadAsync(s.TenantId, db => db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == CrmEvents.MessageQueued).ToListAsync());
        var payload = JsonDocument.Parse(Assert.Single(outbox).PayloadJson).RootElement;
        Assert.Equal(["messageId"], payload.EnumerateObject().Select(p => p.Name));
        Assert.Equal(message.Id, payload.GetProperty("messageId").GetGuid());
    }

    [Fact]
    public void Latest_consent_wins()
    {
        var now = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);
        const string phone = "+12125550123";
        var optIn = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, now.AddDays(-3), ConsentBasis.Written, "form:1");
        var optOut = Row(ContactChannel.Sms, phone, ConsentStatus.OptOut, now.AddDays(-2), ConsentBasis.InboundInitiated);
        var again = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, now.AddDays(-1), ConsentBasis.Written, "form:2");

        // Order of the list does not matter: CapturedAt decides.
        Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Sms, phone, MessagePurpose.Marketing, now, again, optOut, optIn));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn), Check(ContactChannel.Sms, phone, MessagePurpose.Transactional, now, optIn, optOut));
        // The latest opt-out wins for every purpose, on both channels.
        foreach (var purpose in Enum.GetValues<MessagePurpose>())
        {
            Assert.IsType<ConsentDecision.Denied>(Check(ContactChannel.Sms, phone, purpose, now, optIn, optOut));
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.EmailOptedOut), Check(ContactChannel.Email, "a@b.example", purpose, now,
                Row(ContactChannel.Email, "a@b.example", ConsentStatus.OptIn, now.AddDays(-3), ConsentBasis.Written, "x"),
                Row(ContactChannel.Email, "a@b.example", ConsentStatus.OptOut, now.AddDays(-1))));
        }

        // Equal CapturedAt: the later-created row wins (as ConsentQueries.LatestPerContactPoint).
        var tieOut = Row(ContactChannel.Sms, phone, ConsentStatus.OptOut, again.CapturedAt);
        tieOut.CreatedAt = again.CreatedAt.AddMilliseconds(1);
        Assert.IsType<ConsentDecision.Denied>(Check(ContactChannel.Sms, phone, MessagePurpose.Transactional, now, again, tieOut));
    }

    [Fact]
    public async Task Email_refused_after_optout()
    {
        var now = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);
        const string email = "pat@customer.example";
        // No consent row at all: email is allowed (CAN-SPAM is opt-out), whatever the basis of earlier rows.
        Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Email, email, MessagePurpose.Marketing, now));
        Assert.IsType<ConsentDecision.Allowed>(Check(ContactChannel.Email, email, MessagePurpose.Marketing, now,
            Row(ContactChannel.Email, email, ConsentStatus.OptIn, now.AddDays(-1), ConsentBasis.Verbal)));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.EmailOptedOut), Check(ContactChannel.Email, email, MessagePurpose.Conversational, now,
            Row(ContactChannel.Email, email, ConsentStatus.OptOut, now.AddDays(-1))));

        var s = await StoreAsync(DaytimeZone());
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Email, s.Email, ConsentStatus.OptOut, DateTime.UtcNow.AddMinutes(-1));
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Email", contactPoint = "  " + s.Email.ToUpperInvariant() + " ", rooftopId = s.A, subject = "Hello", body = "Hi" }),
            HttpStatusCode.Conflict, ErrorBase + "email-opted-out");
    }

    [Fact]
    public async Task Quiet_hours_respect_dst()
    {
        // 2026-11-01 is the US fall-back day. 21:30 EST that evening is 02:30Z on Nov 2; the next 08:00 EST is 13:00Z.
        var evening = new DateTime(2026, 11, 2, 2, 30, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 11, 1, 21, 30, 0), TimeZoneInfo.ConvertTimeFromUtc(evening, NewYork));
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 11, 2, 13, 0, 0, DateTimeKind.Utc)),
            ConsentPolicy.Check(ContactChannel.Email, "a@b.example", MessagePurpose.Marketing, evening, Default, [NewYork], []));
        // The night before the change: 21:30 EDT (01:30Z Nov 1); the clocks go back at 02:00, so the next 08:00 local is EST: 13:00Z, not 12:00Z.
        var before = new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 10, 31, 21, 30, 0), TimeZoneInfo.ConvertTimeFromUtc(before, NewYork));
        var sms = Row(ContactChannel.Sms, "+12125550123", ConsentStatus.OptIn, before.AddDays(-5), ConsentBasis.Written, "form:1");
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 11, 1, 13, 0, 0, DateTimeKind.Utc)),
            ConsentPolicy.Check(ContactChannel.Sms, "+12125550123", MessagePurpose.Transactional, before, Default, [NewYork], [sms]));
        // Spring forward (2026-03-08): 07:30 EDT is 11:30Z; the window opens at 08:00 EDT = 12:00Z.
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 3, 8, 12, 0, 0, DateTimeKind.Utc)),
            ConsentPolicy.Check(ContactChannel.Sms, "+12125550123", MessagePurpose.Conversational, new DateTime(2026, 3, 8, 11, 30, 0, DateTimeKind.Utc),
                Default, [NewYork], [sms]));
        // 20:59 local is inside, 21:00 is not.
        Assert.IsType<ConsentDecision.Allowed>(ConsentPolicy.Check(ContactChannel.Sms, "+12125550123", MessagePurpose.Conversational,
            new DateTime(2026, 11, 2, 1, 59, 0, DateTimeKind.Utc), Default, [NewYork], [sms]));
        Assert.IsType<ConsentDecision.Deferred>(ConsentPolicy.Check(ContactChannel.Sms, "+12125550123", MessagePurpose.Conversational,
            new DateTime(2026, 11, 2, 2, 0, 0, DateTimeKind.Utc), Default, [NewYork], [sms]));

        // Quiet hours apply to email only for automated and marketing sends.
        Assert.IsType<ConsentDecision.Allowed>(ConsentPolicy.Check(ContactChannel.Email, "a@b.example", MessagePurpose.Conversational, evening, Default, [NewYork], []));
        Assert.IsType<ConsentDecision.Allowed>(ConsentPolicy.Check(ContactChannel.Email, "a@b.example", MessagePurpose.Transactional, evening, Default, [NewYork], []));
        Assert.IsType<ConsentDecision.Deferred>(ConsentPolicy.Check(ContactChannel.Email, "a@b.example", MessagePurpose.Automated, evening, Default, [NewYork], []));
        // A denial is reported before a deferral.
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn),
            ConsentPolicy.Check(ContactChannel.Sms, "+12125550123", MessagePurpose.Conversational, evening, Default, [NewYork], []));

        // Manual send through the API at night: 409 quiet-hours with notBefore.
        var s = await StoreAsync(NightZone());
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-5));
        var problem = await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi" }), HttpStatusCode.Conflict, ErrorBase + "quiet-hours");
        var notBefore = problem.GetProperty("notBefore").GetDateTime().ToUniversalTime();
        Assert.InRange(notBefore, DateTime.UtcNow, DateTime.UtcNow.AddHours(8));
        // Email (conversational) at the same moment is fine.
        await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = "Hello", body = "Hi" }), HttpStatusCode.Accepted);
    }

    [Fact]
    public void Quiet_hours_use_strictest_candidate_zone()
    {
        // Candidate zones: the number's (libphonenumber, IANA) plus the rooftop's.
        var laNumber = QuietHours.CandidateZones("+14155550123", Eastern);
        Assert.Equal(["America/Los_Angeles", "Eastern Standard Time"], laNumber.Select(z => z.Id));
        // A fictional number maps to Etc/Unknown: the rooftop's zone only.
        Assert.Equal(["Eastern Standard Time"], QuietHours.CandidateZones("+15551234567", Eastern).Select(z => z.Id));
        Assert.Equal(["Pacific Standard Time"], QuietHours.CandidateZones(null, Pacific).Select(z => z.Id));

        static ConsentDecision At(DateTime utc, IReadOnlyList<TimeZoneInfo> zones, string phone) =>
            ConsentPolicy.Check(ContactChannel.Sms, phone, MessagePurpose.Conversational, utc, Default, zones,
                [Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), ConsentBasis.Written, "f")]);

        // Pacific number, Eastern rooftop: 20:30 ET (17:30 PT) is inside both windows.
        var eightThirtyEt = new DateTime(2026, 7, 1, 0, 30, 0, DateTimeKind.Utc); // 20:30 EDT on Jun 30
        Assert.IsType<ConsentDecision.Allowed>(At(eightThirtyEt, laNumber, "+14155550123"));
        // 21:30 ET: the rooftop's window closed; the next instant inside both is 08:00 PT (11:00 ET), not 08:00 ET.
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 7, 1, 15, 0, 0, DateTimeKind.Utc)), At(eightThirtyEt.AddHours(1), laNumber, "+14155550123"));

        // Eastern number, Pacific rooftop: 05:30 PT is 08:30 ET, inside the number's window but outside the rooftop's.
        var nyNumber = QuietHours.CandidateZones("+12125550123", Pacific);
        Assert.Equal(["America/New_York", "Pacific Standard Time"], nyNumber.Select(z => z.Id));
        var fiveThirtyPt = new DateTime(2026, 7, 1, 12, 30, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 7, 1, 5, 30, 0), TimeZoneInfo.ConvertTimeFromUtc(fiveThirtyPt, Pacific));
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 7, 1, 15, 0, 0, DateTimeKind.Utc)), At(fiveThirtyPt, nyNumber, "+12125550123"));
    }

    [Fact]
    public void Quiet_hours_deferral_is_the_earliest_instant_allowed_in_every_zone()
    {
        // Well-definedness: the allowed set is the intersection of each zone's daily [start, end) intervals, so its earliest point at
        // or after "now" (if any) is now itself or an instant when some zone's window opens. Brute force over minutes confirms it.
        var zones = new[]
        {
            new[] { NewYork }, [NewYork, Pacific], [TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu"), NewYork],
            [TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"), TimeZoneInfo.FindSystemTimeZoneById("America/Phoenix"), Pacific],
        };
        var windows = new[] { Default, new QuietHoursWindow(new TimeOnly(8, 0), new TimeOnly(20, 0)), new QuietHoursWindow(new TimeOnly(9, 15), new TimeOnly(17, 45)) };
        var rng = new Random(11);
        var starts = new List<DateTime> { new(2026, 3, 8, 6, 0, 0, DateTimeKind.Utc), new(2026, 11, 1, 1, 0, 0, DateTimeKind.Utc) };
        for (var i = 0; i < 40; i++)
            starts.Add(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(rng.Next(0, 365 * 24 * 60)).AddSeconds(rng.Next(0, 60)));

        foreach (var set in zones)
            foreach (var window in windows)
                foreach (var now in starts)
                {
                    var earliest = QuietHours.EarliestAllowed(now, window, set);
                    Assert.NotNull(earliest);
                    var t = earliest!.Value;
                    Assert.True(t >= now);
                    Assert.True(QuietHours.IsAllowed(t, window, set), $"{t:O} not allowed");
                    // No earlier minute boundary (window edges and DST changes fall on whole minutes) is allowed.
                    var probe = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
                    if (probe < now)
                        probe = probe.AddMinutes(1);
                    if (t > now)
                        Assert.False(QuietHours.IsAllowed(now, window, set));
                    for (; probe < t; probe = probe.AddMinutes(1))
                        Assert.False(QuietHours.IsAllowed(probe, window, set), $"{probe:O} allowed before {t:O}");
                }

        // The default 13-hour window always overlaps for two zones (more than half a day), even Guam and Honolulu.
        var guamHonolulu = new[] { TimeZoneInfo.FindSystemTimeZoneById("Pacific/Guam"), TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu") };
        Assert.NotNull(QuietHours.EarliestAllowed(starts[0], Default, guamHonolulu));
        // A narrow window in zones 12-13 hours apart never satisfies both: denied, not deferred forever.
        var narrow = new QuietHoursWindow(new TimeOnly(9, 0), new TimeOnly(17, 0));
        var apart = new[] { NewYork, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai") };
        foreach (var now in starts)
            Assert.Null(QuietHours.EarliestAllowed(now, narrow, apart));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.NoCommonWindow),
            ConsentPolicy.Check(ContactChannel.Email, "a@b.example", MessagePurpose.Marketing, starts[0], narrow, apart, []));
    }

    [Fact]
    public void Quiet_hours_window_is_configurable_per_rooftop()
    {
        var florida = Guid.NewGuid();
        var georgia = Guid.NewGuid();
        var snapshot = Snapshot(
            new() { [QuietHoursWindow.StartKey] = "08:00" },
            new() { [florida] = new() { [QuietHoursWindow.EndKey] = "20:00" } });
        Assert.Equal(new QuietHoursWindow(new TimeOnly(8, 0), new TimeOnly(20, 0)), QuietHoursWindow.Resolve(snapshot, florida));
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(snapshot, georgia));
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(Snapshot(), georgia));
        // Unparseable, or a start not before the end: the default window (never a wider one).
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(Snapshot(new() { [QuietHoursWindow.EndKey] = "9pm" }), georgia));
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(Snapshot(new() { [QuietHoursWindow.StartKey] = "22:00" }), georgia));

        // 20:30 EDT: the Florida store is deferred to 08:00 tomorrow; the Georgia store (default window) may send.
        var eightThirty = new DateTime(2026, 7, 1, 0, 30, 0, DateTimeKind.Utc);
        var sms = Row(ContactChannel.Sms, "+13055550123", ConsentStatus.OptIn, eightThirty.AddDays(-1), ConsentBasis.Written, "f");
        var zones = QuietHours.CandidateZones("+13055550123", Eastern); // a Miami number: America/New_York
        Assert.Equal(new ConsentDecision.Deferred(new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)),
            ConsentPolicy.Check(ContactChannel.Sms, "+13055550123", MessagePurpose.Conversational, eightThirty, QuietHoursWindow.Resolve(snapshot, florida), zones, [sms]));
        Assert.IsType<ConsentDecision.Allowed>(
            ConsentPolicy.Check(ContactChannel.Sms, "+13055550123", MessagePurpose.Conversational, eightThirty, QuietHoursWindow.Resolve(snapshot, georgia), zones, [sms]));
    }

    // ---------------------------------------------------------------- sending

    [Fact]
    public async Task Consent_rechecked_at_send_time()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var messageId = await QueueSmsAsync(s);

        // "STOP" arrives between queue and send.
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptOut, DateTime.UtcNow.AddSeconds(-1), ConsentBasis.InboundInitiated);
        var sms = new RecordingSms();
        await HandleQueuedAsync(s.TenantId, messageId, Service(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(DateTime.UtcNow), sms));

        Assert.Empty(sms.Sent);
        var message = await MessageAsync(s.TenantId, messageId);
        Assert.Equal(DeliveryStatus.Failed, message.DeliveryStatus);
        Assert.Null(message.ProviderMessageId);
        var note = await ReadAsync(s.TenantId, db => db.Set<Activity>().AsNoTracking().SingleAsync(a => a.CustomerId == s.CustomerId));
        Assert.Equal((ActivityKind.Note, MessageService.FailedOutcome), (note.Kind, note.Outcome));
        Assert.Null(note.Direction); // a system note, never counted as contact (R34)
        Assert.Contains("sms-no-optin", note.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Hi there", note.Body, StringComparison.Ordinal);

        // Redelivery of the same event: the message is no longer Queued, nothing happens.
        await HandleQueuedAsync(s.TenantId, messageId, Service(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(DateTime.UtcNow), sms));
        Assert.Empty(sms.Sent);
        Assert.Equal(1, await ReadAsync(s.TenantId, db => db.Set<Activity>().CountAsync(a => a.CustomerId == s.CustomerId)));
    }

    [Fact]
    public async Task Send_is_idempotent_and_records_provider_id()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var messageId = await QueueSmsAsync(s, "Your car is ready");
        var queued = await MessageAsync(s.TenantId, messageId);

        var sms = new RecordingSms();
        var sentAt = DateTime.UtcNow.AddSeconds(5);
        var service = Service(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(sentAt), sms);
        await HandleQueuedAsync(s.TenantId, messageId, service);
        await HandleQueuedAsync(s.TenantId, messageId, service);
        await RunSendJobAsync(s.TenantId, messageId, service);

        var sent = Assert.Single(sms.Sent);
        Assert.Equal((messageId, queued.FromAddress, s.Phone, "Your car is ready"), (sent.MessageId, sent.From, sent.To, sent.Body));
        var message = await MessageAsync(s.TenantId, messageId);
        Assert.Equal(DeliveryStatus.Sent, message.DeliveryStatus);
        Assert.StartsWith("sms-", message.ProviderMessageId, StringComparison.Ordinal);
        Assert.Equal(sentAt, message.SentAt, TimeSpan.FromMilliseconds(5));
        Assert.DoesNotContain("Your car", sent.ToString(), StringComparison.Ordinal); // records never print the body
    }

    [Fact]
    public async Task Deferred_automated_send_schedules_the_send_job()
    {
        var s = await StoreAsync("Eastern Standard Time");
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddDays(-1), ConsentBasis.Written, "form:7");
        // An automated (cadence) message queued directly, as Task 13 will.
        Guid messageId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var conversation = new Conversation { TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, RooftopId = s.A };
            db.Add(conversation);
            var message = new Message
            {
                TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = "+15550000000", ToAddress = s.Phone,
                Body = "Checking in", DeliveryStatus = DeliveryStatus.Queued, SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Automated,
            };
            db.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
        }

        var settings = new FakeSettings(new() { ["TimeZone"] = "Eastern Standard Time" });
        var sms = new RecordingSms();
        var night = new DateTime(2026, 7, 1, 2, 30, 0, DateTimeKind.Utc); // 22:30 EDT
        await HandleQueuedAsync(s.TenantId, messageId, Service(settings, new FixedTime(night), sms));
        Assert.Empty(sms.Sent);
        Assert.Equal(DeliveryStatus.Queued, (await MessageAsync(s.TenantId, messageId)).DeliveryStatus);
        Assert.Equal([new DateTime(2026, 7, 1, 12, 0, 0)], await JobsAsync(s.TenantId, CrmEvents.MessageSendJob, messageId)); // 08:00 EDT

        await RunSendJobAsync(s.TenantId, messageId, Service(settings, new FixedTime(new DateTime(2026, 7, 1, 12, 0, 5, DateTimeKind.Utc)), sms));
        Assert.Single(sms.Sent);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s.TenantId, messageId)).DeliveryStatus);
    }

    [Fact]
    public async Task Deferred_send_job_due_while_suspended_fails_without_a_provider_call()
    {
        // Final review C1: a crm.message.send job (a message deferred by quiet hours) that comes due while the dealer is Suspended: the message
        // is failed by the sending gate (tenant-inactive), no provider call, and nothing goes out after reactivation.
        var s = await StoreAsync("Eastern Standard Time");
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddDays(-1), ConsentBasis.Written, "form:7");
        Guid messageId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var conversation = new Conversation { TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, RooftopId = s.A };
            db.Add(conversation);
            var message = new Message
            {
                TenantId = s.TenantId, ConversationId = conversation.Id, Direction = Direction.Outbound, FromAddress = "+15550000000", ToAddress = s.Phone,
                Body = "Checking in", DeliveryStatus = DeliveryStatus.Queued, SentAt = DateTime.UtcNow, Purpose = MessagePurpose.Automated,
            };
            db.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
        }
        var settings = new FakeSettings(new() { ["TimeZone"] = "Eastern Standard Time" });
        var sms = new RecordingSms();
        await HandleQueuedAsync(s.TenantId, messageId, Service(settings, new FixedTime(new DateTime(2026, 7, 1, 2, 30, 0, DateTimeKind.Utc)), sms));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.MessageSendJob, messageId));

        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Suspended);
        var morning = Service(settings, new FixedTime(new DateTime(2026, 7, 1, 12, 0, 5, DateTimeKind.Utc)), sms);
        await RunSendJobAsync(s.TenantId, messageId, morning);
        Assert.Empty(sms.Sent);
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, messageId)).DeliveryStatus);
        Assert.Contains(SendGateReasons.TenantInactive,
            await ReadAsync(s.TenantId, db => db.Set<Activity>().AsNoTracking().Where(a => a.Outcome == MessageService.FailedOutcome).Select(a => a.Body).SingleAsync()),
            StringComparison.Ordinal);

        await CrmTestData.SetTenantStatusAsync(Sql, s.TenantId, TenantStatus.Active);
        await RunSendJobAsync(s.TenantId, messageId, morning);
        Assert.Empty(sms.Sent);
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, messageId)).DeliveryStatus);
    }

    [Fact]
    public async Task Message_body_never_logged()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var marker = "SECRET-BODY-" + Guid.NewGuid().ToString("N");
        var smsId = await QueueSmsAsync(s, marker + " {{customer.lastName}}");
        var emailId = (await JsonAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = "Subj " + marker, body = marker }), HttpStatusCode.Accepted))
            .GetProperty("messageId").GetGuid();
        Assert.Equal(marker + " Zebulon", (await MessageAsync(s.TenantId, smsId)).Body);

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var service = CrmTestData.Messages(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(DateTime.UtcNow),
            new LoggingSmsProvider(factory.CreateLogger<LoggingSmsProvider>()), new LoggingEmailProvider(factory.CreateLogger<LoggingEmailProvider>()), logs: factory);
        await HandleQueuedAsync(s.TenantId, smsId, service);
        await HandleQueuedAsync(s.TenantId, emailId, service);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s.TenantId, smsId)).DeliveryStatus);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s.TenantId, emailId)).DeliveryStatus);

        // The stub providers log the channel, the recipient's last two digits or domain, and a generated id.
        var smsLog = Assert.Single(capture.Entries, e => e.Category.EndsWith(nameof(LoggingSmsProvider), StringComparison.Ordinal));
        Assert.Contains("**" + s.Phone[^2..], smsLog.AllText, StringComparison.Ordinal);
        var emailLog = Assert.Single(capture.Entries, e => e.Category.EndsWith(nameof(LoggingEmailProvider), StringComparison.Ordinal));
        Assert.Contains("customer.example", emailLog.AllText, StringComparison.Ordinal);

        var secrets = new[] { marker, s.Phone, s.Phone[2..], s.Email, s.Email.Split('@')[0], "Zebulon" };
        foreach (var entry in capture.Entries.Concat(Api.Logs.Entries))
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, entry.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Outbound_message_sets_first_response()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        Guid leadId, otherRooftopLead;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var source = new LeadSource { TenantId = s.TenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
            db.Add(source);
            var lead = new Lead
            {
                TenantId = s.TenantId, RooftopId = s.A, CustomerId = s.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
                ReceivedAt = DateTime.UtcNow.AddMinutes(-20), DesiredYear = 2026, DesiredMake = "Hondo", DesiredModel = "Civix",
            };
            var elsewhere = new Lead
            {
                TenantId = s.TenantId, RooftopId = s.B, CustomerId = s.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
                ReceivedAt = DateTime.UtcNow.AddMinutes(-20),
            };
            db.AddRange(lead, elsewhere);
            await db.SaveChangesAsync();
            leadId = lead.Id;
            otherRooftopLead = elsewhere.Id;
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, leadId, DateTime.UtcNow.AddMinutes(5), Ct);
        }

        // Merge fields come from the lead's vehicle and the sending user.
        var messageId = await QueueSmsAsync(s, "About your {{vehicle.year}} {{vehicle.make}} {{vehicle.model}}");
        Assert.Equal("About your 2026 Hondo Civix", (await MessageAsync(s.TenantId, messageId)).Body);
        // Queuing is not a response.
        Assert.Null(await ReadAsync(s.TenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));

        var sentAt = DateTime.UtcNow.AddSeconds(3);
        await HandleQueuedAsync(s.TenantId, messageId, Service(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(sentAt)));
        var first = await ReadAsync(s.TenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync());
        Assert.Equal(sentAt, first!.Value, TimeSpan.FromMilliseconds(5));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, leadId));
        // A lead at another rooftop is not answered by this store's message.
        Assert.Null(await ReadAsync(s.TenantId, db => db.Set<Lead>().Where(l => l.Id == otherRooftopLead).Select(l => l.FirstResponseAt).SingleAsync()));
    }

    [Fact]
    public async Task No_sender_address_409()
    {
        var s = await StoreAsync(DaytimeZone(), senders: false);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi" }), HttpStatusCode.Conflict, ErrorBase + "no-sender-address");
        // A leads-purpose address is not a sender.
        await Routing.AssignInboundAddressAsync(Sql, s.TenantId, s.A, "Email", $"leads-{Guid.NewGuid():N}@dealer.example", "leads");
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = "s", body = "Hi" }), HttpStatusCode.Conflict, ErrorBase + "no-sender-address");
        Assert.Equal(0, await ReadAsync(s.TenantId, db => db.Set<Message>().CountAsync()));
    }

    [Fact]
    public async Task Send_request_validation_and_scope()
    {
        var s = await StoreAsync(DaytimeZone());
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var uri = $"/api/customers/{s.CustomerId}/messages";
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Call", contactPoint = s.Phone, rooftopId = s.A, body = "Hi" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A }),
            HttpStatusCode.BadRequest, ValidationFailed);
        // Not one of the customer's numbers.
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = FictionalPhone(), rooftopId = s.A, body = "Hi" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "{{customer.ssn}}" }),
            HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = new string('x', 1601) }),
            HttpStatusCode.BadRequest, ValidationFailed);
        // Rooftop outside lead.write scope, unknown customer: 404.
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.B, body = "Hi" }),
            HttpStatusCode.NotFound, ErrorBase + "not-found");
        await ProblemAsync(await s.User.Client.PostAsJsonAsync($"/api/customers/{Guid.NewGuid()}/messages",
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi" }), HttpStatusCode.NotFound, ErrorBase + "not-found");

        // A template of another channel, or of another rooftop, is refused; a tenant-wide one is used and rendered.
        Guid emailTemplate, otherRooftop, tenantWide;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var e = new MessageTemplate { TenantId = s.TenantId, Name = "E", Channel = ContactChannel.Email, Subject = "S", Body = "B", RooftopId = s.A };
            var o = new MessageTemplate { TenantId = s.TenantId, Name = "O", Channel = ContactChannel.Sms, Body = "B", RooftopId = s.B };
            var t = new MessageTemplate { TenantId = s.TenantId, Name = "T", Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}} from {{rooftop.name}}" };
            db.AddRange(e, o, t);
            await db.SaveChangesAsync();
            (emailTemplate, otherRooftop, tenantWide) = (e.Id, o.Id, t.Id);
        }

        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, templateId = emailTemplate }),
            HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, templateId = otherRooftop }),
            HttpStatusCode.BadRequest, ValidationFailed);
        var queued = await JsonAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, templateId = tenantWide }),
            HttpStatusCode.Accepted);
        var rooftopName = await ReadAsync(s.TenantId, db => db.Set<Rooftop>().Where(r => r.Id == s.A).Select(r => r.Name).SingleAsync());
        Assert.Equal($"Hi Pat from {rooftopName}", (await MessageAsync(s.TenantId, queued.GetProperty("messageId").GetGuid())).Body);

        // A second message reuses the conversation.
        var again = await JsonAsync(await s.User.Client.PostAsJsonAsync(uri, new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Again" }),
            HttpStatusCode.Accepted);
        Assert.Equal(queued.GetProperty("conversationId").GetGuid(), again.GetProperty("conversationId").GetGuid());
    }

    [Fact]
    public void Unsupported_provider_is_refused_without_echoing_the_value()
    {
        static IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

        MessagingProviders.Validate(Config());
        MessagingProviders.Validate(Config((MessagingProviders.EmailProviderKey, "Logging"), (MessagingProviders.SmsProviderKey, "Logging")));
        // Plan 4 Task 6: the real providers are no longer refused (the connection table chooses); an unknown name still is, without its value.
        MessagingProviders.Validate(Config((MessagingProviders.SmsProviderKey, "Twilio"), (MessagingProviders.EmailProviderKey, "sendgrid")));
        var e = Assert.Throws<InvalidOperationException>(() => MessagingProviders.Validate(Config((MessagingProviders.SmsProviderKey, "twilio-AC123secret"))));
        Assert.Contains(MessagingProviders.SmsProviderKey, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AC123secret", e.Message, StringComparison.OrdinalIgnoreCase);
        var email = Assert.Throws<InvalidOperationException>(() => MessagingProviders.Validate(Config((MessagingProviders.EmailProviderKey, "SG-pasted-key"))));
        Assert.DoesNotContain("pasted", email.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- fix round 1

    private sealed class HookSms(Func<OutboundSms, Task> onSend) : ISmsProvider
    {
        public async Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            await onSend(sms);
            return new ProviderSendResult("hook-" + Guid.NewGuid().ToString("N"));
        }
    }

    private async Task<Guid> SeedLeadAsync(Guid tenantId, Guid rooftopId, Guid customerId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var source = new LeadSource { TenantId = tenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
        db.Add(source);
        var lead = new Lead
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = DateTime.UtcNow.AddMinutes(-20),
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, lead.Id, DateTime.UtcNow.AddMinutes(5), Ct);
        return lead.Id;
    }

    private Task<DateTime?> FirstResponseAsync(Guid tenantId, Guid leadId) =>
        ReadAsync(tenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync());

    /// <summary>An outbound Queued SMS written directly (as an automated cadence step would be), optionally linked to a lead.</summary>
    private async Task<Guid> SeedOutboundAsync(Store s, MessagePurpose purpose, Guid? leadId = null)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        // Task 12: one live conversation per (customer, channel, rooftop).
        var conversationId = await Conversations.GetOrCreateAsync(db, s.CustomerId, ContactChannel.Sms, s.A, null, DateTime.UtcNow, Ct);
        var message = new Message
        {
            TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = "+15550000000", ToAddress = s.Phone,
            Body = "Checking in", DeliveryStatus = DeliveryStatus.Queued, SentAt = DateTime.UtcNow, Purpose = purpose, LeadId = leadId,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }

    [Fact]
    public async Task Optout_wins_a_full_timestamp_tie()
    {
        var at = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        const string phone = "+12125550123";
        var optIn = Row(ContactChannel.Sms, phone, ConsentStatus.OptIn, at, ConsentBasis.Written, "form:1");
        var optOut = Row(ContactChannel.Sms, phone, ConsentStatus.OptOut, at);
        var noon = at.AddHours(4);
        // Pairs ordered as SQL Server orders uniqueidentifiers; each test case gives the opt-out the smaller and then the larger id.
        Guid[] Pair() => new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(g => new System.Data.SqlTypes.SqlGuid(g)).ToArray();
        var (low, high) = (Pair(), Pair());
        foreach (var (inId, outId) in new[] { (low[1], low[0]), (high[0], high[1]) })
        {
            optIn.Id = inId;
            optOut.Id = outId;
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn), Check(ContactChannel.Sms, phone, MessagePurpose.Transactional, noon, optIn, optOut));
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn), Check(ContactChannel.Sms, phone, MessagePurpose.Transactional, noon, optOut, optIn));
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.EmailOptedOut), Check(ContactChannel.Email, "t@x.example", MessagePurpose.Conversational, noon,
                Row(ContactChannel.Email, "t@x.example", ConsentStatus.OptIn, at), Row(ContactChannel.Email, "t@x.example", ConsentStatus.OptOut, at)));
        }

        // The database view (ConsentQueries, used by the customer 360) agrees, whichever row has the larger id.
        var s = await StoreAsync(DaytimeZone());
        var points = new[] { FictionalPhone(), FictionalPhone() };
        ContactConsent Consent(Guid id, string point, ConsentStatus status) => new()
        {
            Id = id, TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Sms, ContactPoint = point, Status = status, Source = "t",
            CapturedAt = at, Basis = ConsentBasis.Written, EvidenceRef = "f",
        };
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var (a, b) = (Pair(), Pair());
            db.AddRange(
                Consent(a[0], points[0], ConsentStatus.OptOut), Consent(a[1], points[0], ConsentStatus.OptIn),
                Consent(b[0], points[1], ConsentStatus.OptIn), Consent(b[1], points[1], ConsentStatus.OptOut));
            await db.SaveChangesAsync();
        }

        // Force a full tie: same CapturedAt and CreatedAt on every row.
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE crm.ContactConsent SET CreatedAt = @c, CapturedAt = @c WHERE TenantId = @t",
            ("@c", at), ("@t", s.TenantId));
        var latest = await ReadAsync(s.TenantId, db => ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().AsNoTracking()).ToListAsync());
        Assert.Equal(2, latest.Count);
        Assert.All(latest, c => Assert.Equal(ConsentStatus.OptOut, c.Status));
        var rows = await ReadAsync(s.TenantId, db => db.Set<ContactConsent>().AsNoTracking().ToListAsync());
        foreach (var point in points)
            Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsNoOptIn),
                ConsentPolicy.Check(ContactChannel.Sms, point, MessagePurpose.Transactional, noon, Default, [Eastern], rows));
    }

    /// <summary>
    /// Plan 4 Task 1 (replaces Plan 3's "writes nothing after the provider call"): the claim (Sending, the conversation's LastMessageAt)
    /// commits before the provider is called, nothing is written through the host's context, and the first response with its SLA-job
    /// cancel waits for the Sent outcome (fix round 1, I2), stamped with the claim's time.
    /// </summary>
    [Fact]
    public async Task Send_claim_commits_before_the_provider_call_and_first_response_waits_for_sent()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var leadId = await SeedLeadAsync(s.TenantId, s.A, s.CustomerId);
        var settings = new FakeSettings(new() { ["TimeZone"] = zone });
        var sentAt = DateTime.UtcNow;

        // At the moment the provider is called, another connection sees the message Sending and the conversation's LastMessageAt; the
        // lead has no first response yet and its SLA job is still there. The host's context has written nothing.
        PlatformDbContext? hostDb = null;
        var checkedAtCall = false;
        var hook = new HookSms(async sms =>
        {
            await using var other = TenantScope.Create(Sql, s.TenantId);
            var message = await other.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == sms.MessageId);
            Assert.Equal((DeliveryStatus.Sending, 1, (string?)null), (message.DeliveryStatus, message.SendAttempt, message.ProviderMessageId));
            Assert.Null(await other.Set<Lead>().AsNoTracking().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync());
            Assert.Single(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, leadId));
            // Task 12 fix round 1 (I3): forward-only. This test's fixed clock is earlier than the real queue time, so LastMessageAt keeps
            // the later (queue) instant: never moved back.
            var last = (await other.Set<Conversation>().AsNoTracking().Where(c => c.Id == message.ConversationId).Select(c => c.LastMessageAt).SingleAsync())!.Value;
            Assert.True(last >= sentAt.AddMilliseconds(-5), $"{last:O} < {sentAt:O}");
            Assert.Empty(hostDb!.ChangeTracker.Entries());
            checkedAtCall = true;
        });
        var queued = await QueueSmsAsync(s);
        await HandleQueuedAsync(s.TenantId, queued, Service(settings, new FixedTime(sentAt), hook), db => hostDb = db);
        Assert.True(checkedAtCall);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s.TenantId, queued)).DeliveryStatus);
        Assert.Equal(sentAt, (await FirstResponseAsync(s.TenantId, leadId))!.Value, TimeSpan.FromMilliseconds(5));
        Assert.Empty(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, leadId));

        // A transient provider failure (the connection was refused: nothing left): Queued again with the attempt kept, the exception reaches
        // the host, which retries; no first response is recorded for a message that did not go out.
        var otherLead = await SeedLeadAsync(s.TenantId, s.A, s.CustomerId);
        var failing = Service(settings, new FixedTime(sentAt),
            new HookSms(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "provider down")));
        var second = await QueueSmsAsync(s);
        await Assert.ThrowsAsync<HttpRequestException>(() => HandleQueuedAsync(s.TenantId, second, failing));
        var requeued = await MessageAsync(s.TenantId, second);
        Assert.Equal((DeliveryStatus.Queued, 1, (DateTime?)null), (requeued.DeliveryStatus, requeued.SendAttempt, requeued.SendLeaseUntil));
        Assert.Null(await FirstResponseAsync(s.TenantId, otherLead));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, otherLead));
    }

    [Fact]
    public async Task Automated_send_does_not_record_first_response()
    {
        var s = await StoreAsync("Eastern Standard Time");
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddDays(-1), ConsentBasis.Written, "form:7");
        var leadId = await SeedLeadAsync(s.TenantId, s.A, s.CustomerId);
        var settings = new FakeSettings(new() { ["TimeZone"] = "Eastern Standard Time" });
        // 16:00 UTC tomorrow (11:00 or 12:00 Eastern): after the seeded lead's ReceivedAt (real time), since the fallback answers only
        // leads received by the claim's time (Plan 4 Task 1 fix round 2, N1).
        var noon = DateTime.UtcNow.Date.AddDays(1).AddHours(16);
        var sms = new RecordingSms();
        foreach (var purpose in new[] { MessagePurpose.Automated, MessagePurpose.Marketing })
        {
            // Linked or not, an automated message is not a response.
            await HandleQueuedAsync(s.TenantId, await SeedOutboundAsync(s, purpose), Service(settings, new FixedTime(noon), sms));
            await HandleQueuedAsync(s.TenantId, await SeedOutboundAsync(s, purpose, leadId), Service(settings, new FixedTime(noon), sms));
        }

        Assert.Equal(4, sms.Sent.Count);
        Assert.Null(await FirstResponseAsync(s.TenantId, leadId));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, leadId));

        // A transactional one is.
        await HandleQueuedAsync(s.TenantId, await SeedOutboundAsync(s, MessagePurpose.Transactional), Service(settings, new FixedTime(noon), sms));
        Assert.Equal(noon, (await FirstResponseAsync(s.TenantId, leadId))!.Value, TimeSpan.FromMilliseconds(5));
    }

    [Fact]
    public async Task Send_with_lead_id_attributes_only_that_lead()
    {
        var zone = DaytimeZone();
        var s = await StoreAsync(zone);
        await ConsentAsync(s.TenantId, s.CustomerId, ContactChannel.Sms, s.Phone, ConsentStatus.OptIn, DateTime.UtcNow.AddMinutes(-10));
        var first = await SeedLeadAsync(s.TenantId, s.A, s.CustomerId);
        var second = await SeedLeadAsync(s.TenantId, s.A, s.CustomerId);
        var atB = await SeedLeadAsync(s.TenantId, s.B, s.CustomerId);
        var otherCustomer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Other", "Person");
        var foreign = await SeedLeadAsync(s.TenantId, s.A, otherCustomer);
        var uri = $"/api/customers/{s.CustomerId}/messages";

        // The lead must belong to the customer and to the message's rooftop.
        foreach (var bad in new[] { atB, foreign, Guid.NewGuid() })
        {
            var problem = await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri,
                new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi", leadId = bad }), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("leadId", out _));
        }

        var queued = await JsonAsync(await s.User.Client.PostAsJsonAsync(uri,
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = "Hi", leadId = first }), HttpStatusCode.Accepted);
        var messageId = queued.GetProperty("messageId").GetGuid();
        Assert.Equal(first, (await MessageAsync(s.TenantId, messageId)).LeadId);

        var sentAt = DateTime.UtcNow;
        await HandleQueuedAsync(s.TenantId, messageId, Service(new FakeSettings(new() { ["TimeZone"] = zone }), new FixedTime(sentAt)));
        Assert.Equal(sentAt, (await FirstResponseAsync(s.TenantId, first))!.Value, TimeSpan.FromMilliseconds(5));
        Assert.Null(await FirstResponseAsync(s.TenantId, second));
        Assert.Single(await JobsAsync(s.TenantId, CrmEvents.FirstResponseDueJob, second));
        Assert.Null(await FirstResponseAsync(s.TenantId, atB));
    }

    [Fact]
    public void Quiet_hours_window_is_clamped_to_tcpa()
    {
        var rooftop = Guid.NewGuid();
        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var logger = factory.CreateLogger("test");

        // Settings can only narrow the 08:00-21:00 window.
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(
            Snapshot(new() { [QuietHoursWindow.StartKey] = "06:00", [QuietHoursWindow.EndKey] = "23:00" }), rooftop, logger));
        Assert.Equal(new QuietHoursWindow(new TimeOnly(8, 0), new TimeOnly(20, 0)), QuietHoursWindow.Resolve(
            Snapshot(new() { [QuietHoursWindow.StartKey] = "08:00", [QuietHoursWindow.EndKey] = "20:00" }), rooftop, logger));
        Assert.Equal(new QuietHoursWindow(new TimeOnly(9, 30), new TimeOnly(21, 0)), QuietHoursWindow.Resolve(
            Snapshot(new() { [QuietHoursWindow.StartKey] = "09:30", [QuietHoursWindow.EndKey] = "22:15" }), rooftop, logger));
        Assert.Empty(capture.Entries);

        // Empty after clamping (both before 08:00): the default window and a warning naming only the keys.
        Assert.Equal(QuietHoursWindow.Default, QuietHoursWindow.Resolve(
            Snapshot(new() { [QuietHoursWindow.StartKey] = "05:00", [QuietHoursWindow.EndKey] = "07:45" }), rooftop, logger));
        var warning = Assert.Single(capture.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(QuietHoursWindow.StartKey, warning.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("05:00", warning.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("07:45", warning.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("7:45", warning.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Oversized_body_is_rejected_before_the_merge_field_scan()
    {
        var s = await StoreAsync(DaytimeZone());
        var uri = $"/api/customers/{s.CustomerId}/messages";
        // Pathological for a naive "{{ ... }}" scan: many openers, no closer. Over the limit, it is 400 without scanning.
        var hostile = string.Concat(Enumerable.Repeat("{{", TemplateRenderer.MaxEmailLength / 2 + 10));
        var problem = await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri,
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = "s", body = hostile }), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Contains("At most", problem.GetProperty("errors").GetProperty("body").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri,
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = new string('{', 201), body = "Hi" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await s.User.Client.PostAsJsonAsync(uri,
            new { channel = "Sms", contactPoint = s.Phone, rooftopId = s.A, body = string.Concat(Enumerable.Repeat("{{", 801)) }), HttpStatusCode.BadRequest, ValidationFailed);

        // Within the limit, the scan is linear: the same shape just under 100 000 characters validates quickly.
        var near = string.Concat(Enumerable.Repeat("{{", TemplateRenderer.MaxEmailLength / 2 - 1));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(TemplateRenderer.Validate(near));
        Assert.Equal(near, TemplateRenderer.Render(near, new MergeData(), htmlEncode: true));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    // ---------------------------------------------------------------- people data encryption, Task 5

    /// <summary>A key-encryption key that can be made unreachable and back.</summary>
    private sealed class SwitchableKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        public volatile bool Unavailable;

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Unwrap(kekId, wrapped, context);
    }

    private Task<HttpResponseMessage> SendEmailAsync(Store s, string body, string? subject = null) =>
        s.User.Client.PostAsJsonAsync($"/api/customers/{s.CustomerId}/messages",
            new { channel = "Email", contactPoint = s.Email, rooftopId = s.A, subject = subject ?? "Hello", body });

    private Task<int> MessageCountAsync(Guid tenantId) => ReadAsync(tenantId, db => db.Set<Message>().CountAsync());

    /// <summary>
    /// Ruling on Phase 1, items 1 and 2: a sender whose stored values do not decrypt is never merged. A message using a salesperson field is
    /// refused (400 on the field that uses it; nothing stored; one Error with ids only); one without such a field is sent as before.
    /// </summary>
    [Fact]
    public async Task A_customer_message_never_contains_Name_unavailable()
    {
        var s = await StoreAsync(DaytimeZone());
        await TestPeople.BreakAsync(Sql, s.TenantId, s.User.UserId);

        var body = await ProblemAsync(await SendEmailAsync(s, "Regards, {{ Salesperson.Name }}"), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(body.GetProperty("errors").TryGetProperty("body", out _));
        var subject = await ProblemAsync(await SendEmailAsync(s, "Hello", "From {{salesperson.email}}"), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(subject.GetProperty("errors").TryGetProperty("subject", out _));
        Assert.Equal(0, await MessageCountAsync(s.TenantId));
        var logged = Api.Logs.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("(PersonUnreadable)", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, logged.Count);
        Assert.All(logged, e => Assert.Contains(s.User.UserId.ToString(), e.Message, StringComparison.Ordinal));

        var queued = await JsonAsync(await SendEmailAsync(s, "Hi {{customer.firstName}}, see you soon."), HttpStatusCode.Accepted);
        var message = await MessageAsync(s.TenantId, queued.GetProperty("messageId").GetGuid());
        Assert.Equal("Hi Pat, see you soon.", message.Body);
        var texts = await ReadAsync(s.TenantId, db => db.Set<Message>().Select(m => m.Body + " " + m.Subject).ToListAsync());
        Assert.All(texts, t => Assert.DoesNotContain(PeopleDirectory.UnavailableName, t, StringComparison.Ordinal));
        Assert.DoesNotContain(Api.Logs.Entries, e => e.AllText.Contains(s.User.Email, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The salesperson fields come from the people directory: the encrypted name of a converted sender, whatever the plain column says.</summary>
    [Fact]
    public async Task Salesperson_fields_are_filled_through_the_people_directory()
    {
        var s = await StoreAsync(DaytimeZone());
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, s.TenantId, s.User.UserId, s.User.Email, "Sam Seller");
        await TestPeople.DriftPlainNameAsync(Sql, s.TenantId, s.User.UserId, "Drifted Plain");

        var queued = await JsonAsync(await SendEmailAsync(s, "Regards, {{salesperson.name}} ({{salesperson.email}})", "From {{salesperson.name}}"),
            HttpStatusCode.Accepted);
        var message = await MessageAsync(s.TenantId, queued.GetProperty("messageId").GetGuid());
        Assert.Equal(($"Regards, Sam Seller ({s.User.Email})", "From Sam Seller"), (message.Body, message.Subject));
    }

    /// <summary>
    /// A message with no salesperson field never touches the people directory or the key-encryption key: it is queued while the key cannot be
    /// reached; one with such a field answers 503 and stores nothing.
    /// </summary>
    [Fact]
    public async Task A_message_without_salesperson_fields_never_needs_the_key_encryption_key()
    {
        var s = await StoreAsync(DaytimeZone());
        // Under a data key this host has never unwrapped, so reading the sender would need the key-encryption key.
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, s.TenantId, s.User.UserId, s.User.Email, "Sam Seller");
        _kek.Unavailable = true;

        await ProblemAsync(await SendEmailAsync(s, "Regards, {{salesperson.name}}"), HttpStatusCode.ServiceUnavailable, ErrorBase + "service-unavailable");
        Assert.Equal(0, await MessageCountAsync(s.TenantId));
        var queued = await JsonAsync(await SendEmailAsync(s, "Hi {{customer.firstName}}"), HttpStatusCode.Accepted);
        Assert.Equal("Hi Pat", (await MessageAsync(s.TenantId, queued.GetProperty("messageId").GetGuid())).Body);
    }

    [Fact]
    public void Uses_salesperson_finds_the_sending_users_fields_in_any_case_and_spacing()
    {
        Assert.True(TemplateRenderer.UsesSalesperson("Hi {{ SALESPERSON.name }}"));
        Assert.True(TemplateRenderer.UsesSalesperson("{{salesperson.email}}"));
        Assert.False(TemplateRenderer.UsesSalesperson("Hi {{customer.firstName}} from {{rooftop.name}}"));
        Assert.False(TemplateRenderer.UsesSalesperson("salesperson.name without braces"));
        Assert.False(TemplateRenderer.UsesSalesperson(null));
    }
}
