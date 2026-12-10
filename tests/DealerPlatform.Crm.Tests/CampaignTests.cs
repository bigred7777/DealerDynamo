using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Service;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 16: segments, campaigns (API, batch sending job) and unsubscribe links.</summary>
[Collection("platform")]
public sealed class CampaignTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string ValidationFailed = ErrorBase + "validation-failed";
    private const string NotFound = ErrorBase + "not-found";
    private const string InvalidStatus = ErrorBase + "invalid-status";
    private const string Forbidden = ErrorBase + "forbidden";
    private const string PreconditionRequired = ErrorBase + "precondition-required";
    private const string PreconditionFailed = ErrorBase + "precondition-failed";
    private const string Eastern = "Eastern Standard Time";
    private const string PublicBaseUrl = "https://links.dealer.example";
    private const string PostalAddress = "1 Main St, Springfield, IL 62701";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York (EST): inside the 08:00-21:00 window, and later than any real clock during a run.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings(IReadOnlyDictionary<string, string> values) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, values, [], new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed class NullSms : ISmsProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) => Task.FromResult(new ProviderSendResult("s-" + Guid.NewGuid()));
    }

    private sealed class CapturingEmail : IEmailProvider
    {
        public List<OutboundEmail> Sent { get; } = [];

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
        {
            lock (Sent)
                Sent.Add(email);
            return Task.FromResult(new ProviderSendResult("e-" + Guid.NewGuid()));
        }
    }

    private static Microsoft.Extensions.Configuration.IConfiguration Config(params (string Key, string Value)[] values) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static UnsubscribeTokens Tokens(string? key = ApiFactory.UnsubscribeSigningKey, string? previous = null) =>
        new(new UnsubscribeOptions { SigningKey = key, PreviousSigningKey = previous, PublicBaseUrl = PublicBaseUrl });

    // ---------------------------------------------------------------- setup

    private sealed record Ctx(
        SignedInUser User, Guid TenantId, Guid A, Guid B, Guid SmsTemplateId, Guid EmailTemplateId, Dictionary<string, string> Settings);

    private static string FictionalPhone(string areaCode = "555") =>
        "+1" + areaCode + (areaCode == "555" ? Random.Shared.Next(2_000_000, 9_999_999) : 5_550_100 + Random.Shared.Next(0, 99)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A tenant (zone Eastern) with crm sender addresses at rooftop A, a postal address setting at A, a signed-in user holding
    /// <paramref name="permissions"/> (default <c>campaign.manage</c>) at A, and an SMS and an email template.
    /// </summary>
    private async Task<Ctx> SetupAsync(
        string[]? permissions = null, bool postalAddress = true, Func<HttpClient>? newClient = null, int? emailBodyLength = null, bool groupWide = true)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Camp");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { [RooftopClock.SettingKey] = Eastern };
        if (postalAddress)
            settings[CampaignSendJobHandler.PostalAddressKey] = PostalAddress;
        Guid sms, email;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = Eastern });
            if (postalAddress)
                db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = CampaignSendJobHandler.PostalAddressKey, Value = PostalAddress });
            var smsTemplate = new MessageTemplate { TenantId = tenantId, Name = "Spring SMS", Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}}, spring deals at {{rooftop.name}}!" };
            var emailTemplate = new MessageTemplate
            {
                TenantId = tenantId, Name = "Spring email", Channel = ContactChannel.Email, Subject = "Spring deals",
                Body = emailBodyLength is { } length ? new string('x', length) : "<p>Hi {{customer.firstName}}, spring deals!</p>",
            };
            db.AddRange(smsTemplate, emailTemplate);
            await db.SaveChangesAsync();
            (sms, email) = (smsTemplate.Id, emailTemplate.Id);
        }

        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        var user = await TestSignIn.CreateAsync(Sql, newClient ?? _api.NewClient, tenantId, _api.Time);
        // Group-wide by default (U8: such a user's campaigns reach every customer, as these tests assume); rooftop A only otherwise.
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? ["campaign.manage"], groupWide ? [a, b] : [a]);
        return new Ctx(user, tenantId, a, b, sms, email, settings);
    }

    private async Task<Guid> CustomerAsync(
        Guid tenantId, string first, string last, string? email = null, string? phone = null, LifecycleStage stage = LifecycleStage.Prospect,
        Guid? rooftopId = null, ContactLabel phoneLabel = ContactLabel.Mobile)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = first, LastName = last, LifecycleStage = stage, PrimaryRooftopId = rooftopId };
        db.Add(customer);
        if (email is not null)
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = email, Label = ContactLabel.Home, IsPrimary = true });
        if (phone is not null)
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = phone, Label = phoneLabel, IsPrimary = true });
        await db.SaveChangesAsync();
        return customer.Id;
    }

    /// <summary><paramref name="count"/> customers with an email address each, lifecycle <paramref name="stage"/>, in one insert.</summary>
    private async Task<List<Guid>> EmailCustomersAsync(Guid tenantId, int count, LifecycleStage stage = LifecycleStage.Customer)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var customer = new Customer
            {
                TenantId = tenantId, Type = CustomerType.Individual, FirstName = "F" + i.ToString("D3", CultureInfo.InvariantCulture),
                LastName = "L" + i.ToString("D3", CultureInfo.InvariantCulture), LifecycleStage = stage,
            };
            db.Add(customer);
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = $"c{i}-{Guid.NewGuid():N}@customer.example", Label = ContactLabel.Home, IsPrimary = true });
            ids.Add(customer.Id);
        }

        await db.SaveChangesAsync();
        return ids;
    }

    private async Task ConsentAsync(Guid tenantId, ContactChannel channel, string point, ConsentStatus status, ConsentBasis basis, string? evidence = "form:test")
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, Channel = channel, ContactPoint = point, Status = status, Source = "test", Basis = basis, EvidenceRef = evidence,
            CapturedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
    }

    private static string Definition(string field, string op, object value) =>
        JsonSerializer.Serialize(new { all = new[] { new { field, op, value } } });

    private static Task<HttpResponseMessage> CreateAsync(
        Ctx c, string? definition = null, Guid? segmentId = null, bool sms = false, Guid? rooftopId = null, string name = "Spring", bool template = true,
        SignedInUser? as_ = null) =>
        (as_ ?? c.User).Client.PostAsJsonAsync("/api/campaigns", new
        {
            name, type = "EquityMining", rooftopId = rooftopId ?? c.A, segmentId,
            segmentDefinition = definition is null ? (JsonElement?)null : JsonDocument.Parse(definition).RootElement,
            messageTemplateId = template ? (sms ? c.SmsTemplateId : c.EmailTemplateId) : (Guid?)null,
        });

    private static async Task<Guid> CreateOkAsync(Ctx c, string? definition = null, bool sms = false, Guid? segmentId = null)
    {
        var response = await CreateAsync(c, definition, segmentId, sms);
        var body = await JsonAsync(response, HttpStatusCode.Created);
        Assert.NotNull(response.Headers.ETag);
        return body.GetProperty("id").GetGuid();
    }

    private static async Task<string> ETagAsync(Ctx c, Guid id)
    {
        var response = await c.User.Client.GetAsync($"/api/campaigns/{id}");
        await JsonAsync(response, HttpStatusCode.OK);
        return response.Headers.ETag!.Tag;
    }

    private static async Task<HttpResponseMessage> SendAsync(Ctx c, HttpMethod method, string path, object? body, string? etag, bool current = false)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (current)
            etag = await ETagAsync(c, Guid.Parse(path.Split('/')[3]));
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await c.User.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> ScheduleAsync(Ctx c, Guid id, DateTime at, string? etag = null) =>
        SendAsync(c, HttpMethod.Post, $"/api/campaigns/{id}/schedule", new { scheduledAt = at }, etag, current: etag is null);

    private static Task<HttpResponseMessage> CancelAsync(Ctx c, Guid id) =>
        SendAsync(c, HttpMethod.Post, $"/api/campaigns/{id}/cancel", null, null, current: true);

    private static async Task ScheduleNowAsync(Ctx c, Guid id) =>
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddHours(-1))).StatusCode);

    private Task<Campaign> CampaignAsync(Ctx c, Guid id) => ReadAsync(c.TenantId, db => db.Set<Campaign>().AsNoTracking().SingleAsync(x => x.Id == id));

    private Task<List<CampaignSend>> SendsAsync(Ctx c, Guid id) =>
        ReadAsync(c.TenantId, db => db.Set<CampaignSend>().AsNoTracking().Where(s => s.CampaignId == id).ToListAsync());

    private Task<List<Message>> OutboundAsync(Ctx c) =>
        ReadAsync(c.TenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Outbound).ToListAsync());

    private async Task<List<DateTime>> JobsAsync(Ctx c, Guid campaignId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", c.TenantId), ("@k", CrmEvents.CampaignSendJob), ("@r", campaignId)))
        .Select(r => (DateTime)r[0]!).ToList();

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private MessageService Messages(Ctx c, DateTime now, IEmailProvider? email = null, UnsubscribeTokens? tokens = null) =>
        CrmTestData.Messages(new FakeSettings(c.Settings), new FixedTime(now), new NullSms(), email ?? new CapturingEmail(), tokens ?? Tokens());

    /// <summary>Runs the campaign job as SchedulerHost does (one transaction: handler, save, commit), at <paramref name="now"/>; rolled back when <paramref name="commit"/> is false.</summary>
    private async Task RunJobAsync(
        Ctx c, Guid campaignId, DateTime now, IEmailProvider? email = null, bool commit = true, CampaignSendOptions? options = null,
        UnsubscribeTokens? tokens = null, Dictionary<string, string>? settingsOverride = null)
    {
        var time = new FixedTime(now);
        var settings = new FakeSettings(settingsOverride ?? c.Settings);
        var handler = new CampaignSendJobHandler(
            Messages(c, now, email, tokens), CrmTestData.Resolver(settings, time, new NullSms(), email ?? new CapturingEmail()), CrmTestData.Allowance(settings), tokens ?? Tokens(), settings, time, options ?? new CampaignSendOptions(), NullLogger<CampaignSendJobHandler>.Instance);
        Assert.Equal(CrmEvents.CampaignSendJob, handler.Kind);
        await using var db = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        if (commit)
            await tx.CommitAsync(Ct);
        else
            await tx.RollbackAsync(Ct);
    }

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

    // ---------------------------------------------------------------- segments

    /// <summary>
    /// Ann (Prospect, rooftop A, email + mobile, owns a 2015 Honda, bought 2018 and 2020, serviced 2024), Ben (Customer, rooftop B, email,
    /// owns a 2022 Toyota, bought 2024), Cat (Lost, no rooftop, mobile, created 2020), Dan (Customer, rooftop A, home phone, a previous
    /// 2010 Ford, a quoted deal and an open repair order only), Eli (Lost, no rooftop, a non-primary email and a non-primary mobile).
    /// </summary>
    private async Task<Dictionary<string, Guid>> SegmentDataAsync(Guid tenantId, Guid a, Guid b)
    {
        var ann = await CustomerAsync(tenantId, "Ann", "Ames", "ann@customer.example", FictionalPhone(), LifecycleStage.Prospect, a);
        var ben = await CustomerAsync(tenantId, "Ben", "Bell", "ben@customer.example", null, LifecycleStage.Customer, b);
        var cat = await CustomerAsync(tenantId, "Cat", "Cole", null, FictionalPhone(), LifecycleStage.Lost);
        var dan = await CustomerAsync(tenantId, "Dan", "Dorn", null, FictionalPhone(), LifecycleStage.Customer, a, ContactLabel.Home);
        await using var db = TenantScope.Create(Sql, tenantId);
        // Eli has an email address and a mobile, neither primary: nothing a campaign would send to (fix round 1, M4).
        var eli = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = "Eli", LastName = "Eck", LifecycleStage = LifecycleStage.Lost };
        db.Add(eli);
        db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = eli.Id, Address = "eli@customer.example", Label = ContactLabel.Work, IsPrimary = false });
        db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = eli.Id, Number = FictionalPhone(), Label = ContactLabel.Mobile, IsPrimary = false });
        await db.Set<Customer>().Where(x => x.Id == cat).ExecuteUpdateAsync(u => u.SetProperty(x => x.CreatedAt, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        Vehicle Car(int year, string make) => new() { TenantId = tenantId, Year = year, Make = make, Model = "M" };
        var honda = Car(2015, "Honda");
        var toyota = Car(2022, "Toyota");
        var ford = Car(2010, "Ford");
        db.AddRange(honda, toyota, ford);
        db.Add(new CustomerVehicle { TenantId = tenantId, CustomerId = ann, VehicleId = honda.Id, Relationship = VehicleRelationship.Owner });
        db.Add(new CustomerVehicle { TenantId = tenantId, CustomerId = ben, VehicleId = toyota.Id, Relationship = VehicleRelationship.Owner });
        db.Add(new CustomerVehicle
        {
            TenantId = tenantId, CustomerId = dan, VehicleId = ford.Id, Relationship = VehicleRelationship.Previous, ToDate = new DateOnly(2019, 1, 1),
        });

        void Deal(Guid customer, DealStatus status, DateTime contracted, DateTime? delivered)
        {
            var deal = new Deal
            {
                TenantId = tenantId, RooftopId = a, DealNumber = "D" + Guid.NewGuid().ToString("N")[..8], Type = DealType.Retail, Status = status,
                ContractedAt = contracted, DeliveredAt = delivered,
            };
            db.Add(deal);
            db.Add(new DealBuyer { TenantId = tenantId, RooftopId = a, DealId = deal.Id, CustomerId = customer, Role = BuyerRole.Buyer });
        }

        Deal(ann, DealStatus.Booked, Utc(2018, 1, 1), Utc(2018, 1, 2));
        Deal(ann, DealStatus.Contracted, Utc(2020, 6, 1), null);
        Deal(ben, DealStatus.Booked, Utc(2024, 1, 10), Utc(2024, 1, 15));
        Deal(dan, DealStatus.Quote, Utc(2019, 1, 1), null);

        db.Add(new RepairOrder
        {
            TenantId = tenantId, RooftopId = a, RONumber = "R" + Guid.NewGuid().ToString("N")[..8], CustomerId = ann, VehicleId = honda.Id,
            OpenedAt = Utc(2024, 2, 28), ClosedAt = Utc(2024, 3, 1), Status = RoStatus.Closed,
        });
        db.Add(new RepairOrder
        {
            TenantId = tenantId, RooftopId = a, RONumber = "R" + Guid.NewGuid().ToString("N")[..8], CustomerId = dan, VehicleId = ford.Id,
            OpenedAt = Utc(2025, 2, 28), Status = RoStatus.Open,
        });
        await db.SaveChangesAsync();
        return new Dictionary<string, Guid>(StringComparer.Ordinal) { ["Ann"] = ann, ["Ben"] = ben, ["Cat"] = cat, ["Dan"] = dan, ["Eli"] = eli.Id };
    }

    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 12, 0, 0, DateTimeKind.Utc);

    private static Task<List<Guid>> MatchAsync(PlatformDbContext db, string json) =>
        db.Set<Customer>().Where(new SegmentCompiler(db).Compile(JsonDocument.Parse(json).RootElement)).Select(x => x.Id).ToListAsync();

    [Theory]
    [InlineData("""{"all":[{"field":"lifecycleStage","op":"eq","value":"Prospect"}]}""", "Ann")]
    [InlineData("""{"all":[{"field":"lifecycleStage","op":"in","value":["Customer","lost"]}]}""", "Ben,Cat,Dan,Eli")]
    [InlineData("""{"all":[{"field":"primaryRooftopId","op":"eq","value":"{A}"}]}""", "Ann,Dan")]
    [InlineData("""{"all":[{"field":"primaryRooftopId","op":"in","value":["{B}"]}]}""", "Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleYear","op":"lt","value":2020}]}""", "Ann")]
    [InlineData("""{"all":[{"field":"ownsVehicleYear","op":"lte","value":2022}]}""", "Ann,Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleYear","op":"gt","value":2015}]}""", "Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleYear","op":"gte","value":2015}]}""", "Ann,Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleYear","op":"eq","value":2022}]}""", "Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleMake","op":"eq","value":"toyota"}]}""", "Ben")]
    [InlineData("""{"all":[{"field":"ownsVehicleMake","op":"in","value":["HONDA","Ford"]}]}""", "Ann")]
    [InlineData("""{"all":[{"field":"lastPurchaseDate","op":"before","value":"2023-01-01"}]}""", "Ann")]
    [InlineData("""{"all":[{"field":"lastPurchaseDate","op":"before","value":"2019-01-01"}]}""", "")]
    [InlineData("""{"all":[{"field":"lastPurchaseDate","op":"after","value":"2023-01-01T00:00:00Z"}]}""", "Ben")]
    [InlineData("""{"all":[{"field":"lastServiceDate","op":"after","value":"2024-01-01"}]}""", "Ann")]
    [InlineData("""{"all":[{"field":"lastServiceDate","op":"before","value":"2024-01-01"}]}""", "")]
    [InlineData("""{"all":[{"field":"createdAt","op":"before","value":"2021-01-01"}]}""", "Cat")]
    [InlineData("""{"all":[{"field":"createdAt","op":"after","value":"2021-01-01T00:00:00+02:00"}]}""", "Ann,Ben,Dan,Eli")]
    [InlineData("""{"all":[{"field":"hasEmail","op":"eq","value":true}]}""", "Ann,Ben")]
    [InlineData("""{"all":[{"field":"hasEmail","op":"eq","value":false}]}""", "Cat,Dan,Eli")]
    [InlineData("""{"all":[{"field":"hasMobile","op":"eq","value":true}]}""", "Ann,Cat")]
    [InlineData("""{"all":[{"field":"hasMobile","op":"eq","value":false}]}""", "Ben,Dan,Eli")]
    [InlineData("""{"any":[{"field":"lifecycleStage","op":"eq","value":"Lost"},{"all":[{"field":"hasEmail","op":"eq","value":true},{"field":"ownsVehicleYear","op":"gt","value":2020}]}]}""", "Ben,Cat,Eli")]
    [InlineData("""{"all":[{"field":"primaryRooftopId","op":"eq","value":"{A}"},{"field":"lifecycleStage","op":"eq","value":"Customer"}]}""", "Dan")]
    public async Task Segment_compiles_whitelisted_fields(string definition, string expected)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Seg");
        var people = await SegmentDataAsync(tenantId, a, b);
        await using var db = TenantScope.Create(Sql, tenantId);
        var json = definition.Replace("{A}", a.ToString(), StringComparison.Ordinal).Replace("{B}", b.ToString(), StringComparison.Ordinal);

        // Translated by EF and run in SQL Server (client evaluation would throw).
        var matched = await MatchAsync(db, json);

        var names = people.Where(p => matched.Contains(p.Value)).Select(p => p.Key).Order(StringComparer.Ordinal);
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), names);
    }

    [Fact]
    public async Task Unknown_field_or_op_400()
    {
        await using (var db = TenantScope.Create(Sql, null))
        {
            var compiler = new SegmentCompiler(db);
            foreach (var bad in new[]
                     {
                         """{"all":[{"field":"ssn","op":"eq","value":"1"}]}""",
                         """{"all":[{"field":"lifecycleStage","op":"like","value":"Pro%"}]}""",
                         """{"all":[{"field":"lifecycleStage","op":"eq","value":5}]}""",
                         """{"all":[{"field":"lifecycleStage","op":"eq","value":"Emperor"}]}""",
                         """{"all":[{"field":"createdAt","op":"eq","value":"2021-01-01"}]}""",
                         """{"all":[{"field":"lifecycleStage","op":"eq","value":"Prospect","extra":1}]}""",
                         """{"some":[{"field":"lifecycleStage","op":"eq","value":"Prospect"}]}""",
                         """{"all":[{"field":"lifecycleStage","op":"eq"}]}""",
                         """{"all":[]}""",
                         """[{"field":"lifecycleStage","op":"eq","value":"Prospect"}]""",
                     })
                Assert.Throws<SegmentDefinitionException>(() => compiler.Compile(JsonDocument.Parse(bad).RootElement));
        }

        var c = await SetupAsync();
        await ProblemAsync(await CreateAsync(c, Definition("ssn", "eq", "1")), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await CreateAsync(c, Definition("lifecycleStage", "like", "x")), HttpStatusCode.BadRequest, ValidationFailed);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Prospect"));
        var patch = await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{id}",
            new { segmentDefinition = JsonDocument.Parse(Definition("hasEmail", "eq", "yes")).RootElement }, null, current: true);
        await ProblemAsync(patch, HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal(0, await ReadAsync(c.TenantId, db => db.Set<Campaign>().CountAsync(x => x.Name != "Spring")));
    }

    [Fact]
    public async Task Segment_limits_400()
    {
        static string Cond(int i) => $$"""{"field":"ownsVehicleYear","op":"gt","value":{{1990 + (i % 30)}}}""";
        var fifty = string.Join(",", Enumerable.Range(0, 50).Select(Cond));
        var fiftyOne = string.Join(",", Enumerable.Range(0, 51).Select(Cond));
        var hundred = string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"M{i}\""));
        var hundredOne = string.Join(",", Enumerable.Range(0, 101).Select(i => $"\"M{i}\""));
        var cond = Cond(1);
        await using var db = TenantScope.Create(Sql, null);
        var compiler = new SegmentCompiler(db);

        // Within the limits: two levels, 50 conditions (nested ones count), 100 values in an `in`.
        compiler.Compile(JsonDocument.Parse($$"""{"all":[{{cond}},{"any":[{{cond}},{{cond}}]}]}""").RootElement);
        compiler.Compile(JsonDocument.Parse($$"""{"all":[{{fifty}}]}""").RootElement);
        compiler.Compile(JsonDocument.Parse($$"""{"all":[{"field":"ownsVehicleMake","op":"in","value":[{{hundred}}]}]}""").RootElement);

        foreach (var bad in new[]
                 {
                     $$"""{"all":[{"any":[{"all":[{{cond}}]}]}]}""",
                     $$"""{"all":[{{fiftyOne}}]}""",
                     $$"""{"all":[{{string.Join(",", Enumerable.Range(0, 49).Select(Cond))}},{"any":[{{cond}},{{cond}}]}]}""",
                     $$"""{"all":[{"field":"ownsVehicleMake","op":"in","value":[{{hundredOne}}]}]}""",
                     """{"all":[{"field":"ownsVehicleMake","op":"in","value":[]}]}""",
                     """{"all":[{"field":"lastPurchaseDate","op":"before","value":"not-a-date"}]}""",
                     """{"all":[{"field":"lastPurchaseDate","op":"before","value":"01/02/2026"}]}""",
                     """{"all":[{"field":"createdAt","op":"after","value":20260101}]}""",
                     """{"all":[{"field":"hasEmail","op":"eq","value":"yes"}]}""",
                     """{"all":[{"field":"ownsVehicleYear","op":"gt","value":"2015"}]}""",
                     """{"all":[{"field":"ownsVehicleYear","op":"gt","value":2015.5}]}""",
                     """{"all":[{"field":"primaryRooftopId","op":"eq","value":"not-a-guid"}]}""",
                     """{"all":[{"field":"lifecycleStage","op":"in","value":"Prospect"}]}""",
                 })
            Assert.Throws<SegmentDefinitionException>(() => compiler.Compile(JsonDocument.Parse(bad).RootElement));
    }

    [Fact]
    public async Task Preview_counts_match_segment()
    {
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 25, LifecycleStage.Customer);
        await EmailCustomersAsync(c.TenantId, 3, LifecycleStage.Prospect);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));

        var body = await JsonAsync(await c.User.Client.PostAsync($"/api/campaigns/{id}/preview", null), HttpStatusCode.OK);

        var expected = await ReadAsync(c.TenantId, db => db.Set<Customer>().Where(x => x.LifecycleStage == LifecycleStage.Customer)
            .OrderBy(x => x.LastName).ThenBy(x => x.FirstName).ThenBy(x => x.Id).Select(x => x.Id).ToListAsync());
        Assert.Equal(25, body.GetProperty("count").GetInt32());
        Assert.Equal(expected.Count, body.GetProperty("count").GetInt32());
        var sample = body.GetProperty("sample").EnumerateArray().ToList();
        Assert.Equal(expected.Take(20), sample.Select(s => s.GetProperty("id").GetGuid()));
        Assert.Equal("F000 L000", sample[0].GetProperty("name").GetString());

        // A saved segment previews the same way; neither or both is 400.
        Guid segmentId;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var segment = new Segment { TenantId = c.TenantId, Name = "Prospects", DefinitionJson = Definition("lifecycleStage", "eq", "Prospect") };
            db.Add(segment);
            await db.SaveChangesAsync();
            segmentId = segment.Id;
        }

        var bySegment = await CreateOkAsync(c, segmentId: segmentId);
        Assert.Equal(3, (await JsonAsync(await c.User.Client.PostAsync($"/api/campaigns/{bySegment}/preview", null), HttpStatusCode.OK)).GetProperty("count").GetInt32());
        var none = await CreateOkAsync(c);
        await ProblemAsync(await c.User.Client.PostAsync($"/api/campaigns/{none}/preview", null), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await CreateAsync(c, Definition("lifecycleStage", "eq", "Prospect"), segmentId), HttpStatusCode.BadRequest, ValidationFailed);
    }

    // ---------------------------------------------------------------- sending

    [Fact]
    public async Task Campaign_sends_in_batches_and_completes()
    {
        var c = await SetupAsync();
        var customers = await EmailCustomersAsync(c.TenantId, 205);
        await EmailCustomersAsync(c.TenantId, 2, LifecycleStage.Lost);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        Assert.Equal(CampaignStatus.Scheduled, (await CampaignAsync(c, id)).Status);
        Assert.Single(await JobsAsync(c, id));

        // First run: the audience is snapshotted, the campaign is Sending and the first 200 are queued; the job comes back in 1 s.
        await RunJobAsync(c, id, Daytime);
        var campaign = await CampaignAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, campaign.Status);
        Assert.NotNull(campaign.SegmentDefinitionJson);
        Assert.Equal(205, await ReadAsync(c.TenantId, db => db.Set<CampaignAudience>().CountAsync(x => x.CampaignId == id)));
        var sends = await SendsAsync(c, id);
        Assert.Equal(200, sends.Count);
        Assert.All(sends, s => Assert.Equal((CampaignSendStatus.Sent, ContactChannel.Email), (s.Status, s.Channel)));
        Assert.Equal([Daytime.AddSeconds(1)], await JobsAsync(c, id));

        // Second run: the last 5, then Sent.
        await RunJobAsync(c, id, Daytime.AddSeconds(1));
        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
        sends = await SendsAsync(c, id);
        Assert.Equal(customers.Order(), sends.Select(s => s.CustomerId).Order());
        var messages = await OutboundAsync(c);
        Assert.Equal(205, messages.Count);
        Assert.Equal(messages.Select(m => m.Id).Order(), sends.Select(s => s.MessageId!.Value).Order());
        Assert.All(messages, m => Assert.Equal((MessagePurpose.Marketing, false, DeliveryStatus.Queued), (m.Purpose, m.CountsAsResponse, m.DeliveryStatus)));
        Assert.Equal(205, (await ReadAsync(c.TenantId, db => db.Set<OutboxMessage>().CountAsync(m => m.RoutingKey == CrmEvents.MessageQueued))));

        // Footer: a working unsubscribe link for the recipient's email row, and the rooftop's postal address (CAN-SPAM).
        var first = messages[0];
        var emailId = await ReadAsync(c.TenantId, db => db.Set<CustomerEmail>().Where(e => e.Address == first.ToAddress).Select(e => e.Id).SingleAsync());
        Assert.Contains(PublicBaseUrl + "/u/", first.Body, StringComparison.Ordinal);
        Assert.Contains("1 Main St, Springfield, IL 62701", first.Body, StringComparison.Ordinal);
        // Exactly one footer (final review I3: MessageService adds it; the campaign job no longer does).
        Assert.All(messages, m => Assert.Single(System.Text.RegularExpressions.Regex.Matches(m.Body, "Unsubscribe</a>")));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(first.Body, "You are receiving this email from"));
        var token = first.ListUnsubscribeUrl![(PublicBaseUrl.Length + 3)..];
        Assert.Contains(first.ListUnsubscribeUrl, first.Body, StringComparison.Ordinal);
        Assert.True(Tokens().TryVerify(token, out var tenantId, out var verifiedEmail));
        Assert.Equal((c.TenantId, emailId), (tenantId, verifiedEmail));

        // A run after completion does nothing.
        await RunJobAsync(c, id, Daytime.AddSeconds(2));
        Assert.Equal(205, (await OutboundAsync(c)).Count);
    }

    [Fact]
    public async Task Opted_out_recipients_skipped_with_reason()
    {
        var c = await SetupAsync();
        var ok = await CustomerAsync(c.TenantId, "Oki", "Doki", "oki@customer.example", stage: LifecycleStage.Customer);
        var optedOut = await CustomerAsync(c.TenantId, "Opt", "Out", "out@customer.example", stage: LifecycleStage.Customer);
        await ConsentAsync(c.TenantId, ContactChannel.Email, "out@customer.example", ConsentStatus.OptOut, ConsentBasis.InboundInitiated);
        var noEmail = await CustomerAsync(c.TenantId, "No", "Email", phone: FictionalPhone(), stage: LifecycleStage.Customer);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        await RunJobAsync(c, id, Daytime);

        var sends = (await SendsAsync(c, id)).ToDictionary(s => s.CustomerId);
        Assert.Equal((CampaignSendStatus.Sent, (string?)null), (sends[ok].Status, sends[ok].Error));
        Assert.Equal((CampaignSendStatus.Skipped, ConsentPolicy.EmailOptedOut), (sends[optedOut].Status, sends[optedOut].Error));
        Assert.Equal((CampaignSendStatus.Skipped, "no-contact"), (sends[noEmail].Status, sends[noEmail].Error));
        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);

        // SMS: written consent with evidence is required for marketing; a verbal opt-in or none is skipped with the policy's reason.
        var written = FictionalPhone();
        var verbal = FictionalPhone();
        var smsOk = await CustomerAsync(c.TenantId, "Sam", "Ok", phone: written, stage: LifecycleStage.Lost);
        var smsVerbal = await CustomerAsync(c.TenantId, "Val", "Verbal", phone: verbal, stage: LifecycleStage.Lost);
        var smsNone = await CustomerAsync(c.TenantId, "Nia", "None", phone: FictionalPhone(), stage: LifecycleStage.Lost);
        var smsHome = await CustomerAsync(c.TenantId, "Hal", "Home", "hal@customer.example", FictionalPhone(), LifecycleStage.Lost, phoneLabel: ContactLabel.Home);
        await ConsentAsync(c.TenantId, ContactChannel.Sms, written, ConsentStatus.OptIn, ConsentBasis.Written);
        await ConsentAsync(c.TenantId, ContactChannel.Sms, verbal, ConsentStatus.OptIn, ConsentBasis.Verbal);
        var sms = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Lost"), sms: true);
        await ScheduleNowAsync(c, sms);
        await RunJobAsync(c, sms, Daytime);

        sends = (await SendsAsync(c, sms)).ToDictionary(s => s.CustomerId);
        Assert.Equal((CampaignSendStatus.Sent, ContactChannel.Sms), (sends[smsOk].Status, sends[smsOk].Channel));
        Assert.Equal((CampaignSendStatus.Skipped, ConsentPolicy.SmsRequiresWrittenConsent), (sends[smsVerbal].Status, sends[smsVerbal].Error));
        Assert.Equal((CampaignSendStatus.Skipped, ConsentPolicy.SmsNoOptIn), (sends[smsNone].Status, sends[smsNone].Error));
        Assert.Equal((CampaignSendStatus.Skipped, "no-contact"), (sends[smsHome].Status, sends[smsHome].Error));
        var text = Assert.Single(await OutboundAsync(c), m => m.ToAddress == written);
        Assert.EndsWith(MessageService.SmsStopFooter, text.Body, StringComparison.Ordinal);
        Assert.Null(text.ListUnsubscribeUrl);
    }

    [Fact]
    public async Task Quiet_hours_defer_batch()
    {
        var c = await SetupAsync();
        // 08:30 in New York, 05:30 in San Francisco: the Eastern number may be texted now, the Pacific one from 08:00 Pacific (16:00 UTC).
        var morning = new DateTime(2031, 1, 7, 13, 30, 0, DateTimeKind.Utc);
        var pacificOpens = new DateTime(2031, 1, 7, 16, 0, 0, DateTimeKind.Utc);
        var east = FictionalPhone("212");
        var west = FictionalPhone("415");
        var eastId = await CustomerAsync(c.TenantId, "Eve", "East", phone: east, stage: LifecycleStage.Customer);
        var westId = await CustomerAsync(c.TenantId, "Wes", "West", phone: west, stage: LifecycleStage.Customer);
        var noOptIn = await CustomerAsync(c.TenantId, "Nat", "None", phone: FictionalPhone("415"), stage: LifecycleStage.Customer);
        await ConsentAsync(c.TenantId, ContactChannel.Sms, east, ConsentStatus.OptIn, ConsentBasis.Written);
        await ConsentAsync(c.TenantId, ContactChannel.Sms, west, ConsentStatus.OptIn, ConsentBasis.Written);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"), sms: true);
        await ScheduleNowAsync(c, id);

        await RunJobAsync(c, id, morning);

        var sends = (await SendsAsync(c, id)).ToDictionary(s => s.CustomerId);
        Assert.Equal(CampaignSendStatus.Sent, sends[eastId].Status);
        Assert.Equal((CampaignSendStatus.Skipped, ConsentPolicy.SmsNoOptIn), (sends[noOptIn].Status, sends[noOptIn].Error));
        Assert.False(sends.ContainsKey(westId)); // not skipped: still pending, with a not-before time
        var audience = await ReadAsync(c.TenantId, db => db.Set<CampaignAudience>().AsNoTracking().Where(x => x.CampaignId == id).ToDictionaryAsync(x => x.CustomerId));
        Assert.Equal(pacificOpens, audience[westId].NotBefore);
        Assert.Equal(CampaignStatus.Sending, (await CampaignAsync(c, id)).Status);
        Assert.Equal([pacificOpens], await JobsAsync(c, id));

        // An early run (still Pacific night) neither picks the deferred recipient again nor moves the job earlier.
        await RunJobAsync(c, id, morning.AddMinutes(5));
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Single(await OutboundAsync(c));
        Assert.Equal([pacificOpens], await JobsAsync(c, id));

        // At 08:00 Pacific the rest goes out and the campaign is done.
        await RunJobAsync(c, id, pacificOpens);
        sends = (await SendsAsync(c, id)).ToDictionary(s => s.CustomerId);
        Assert.Equal(CampaignSendStatus.Sent, sends[westId].Status);
        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
        Assert.Equal(2, (await OutboundAsync(c)).Count);
    }

    [Fact]
    public async Task Cancel_stops_sending()
    {
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 203);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        await RunJobAsync(c, id, Daytime);
        Assert.Equal(200, (await SendsAsync(c, id)).Count);

        Assert.Equal(HttpStatusCode.NoContent, (await CancelAsync(c, id)).StatusCode);
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignAsync(c, id)).Status);
        Assert.Empty(await JobsAsync(c, id));

        // A run that was already claimed stops at once.
        await RunJobAsync(c, id, Daytime.AddSeconds(1));
        Assert.Equal(200, (await SendsAsync(c, id)).Count);
        Assert.Equal(200, (await OutboundAsync(c)).Count);
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignAsync(c, id)).Status);
    }

    [Fact]
    public async Task Rerun_never_sends_twice()
    {
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 3);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);

        // A run that crashes before commit leaves nothing behind: no audience, no sends, no messages.
        await RunJobAsync(c, id, Daytime, commit: false);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Empty(await OutboundAsync(c));
        Assert.Equal(CampaignStatus.Scheduled, (await CampaignAsync(c, id)).Status);

        // Two runs at once (a lease expiry): the campaign row lock makes them take turns, and the second finds everyone done.
        await Task.WhenAll(RunJobAsync(c, id, Daytime), RunJobAsync(c, id, Daytime));
        Assert.Equal(3, (await SendsAsync(c, id)).Count);
        Assert.Equal(3, (await OutboundAsync(c)).Count);

        // Even forced back to Sending, a rerun finds the CampaignSend rows and queues nothing.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Campaign>().Where(x => x.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, CampaignStatus.Sending));
        await RunJobAsync(c, id, Daytime.AddSeconds(5));
        Assert.Equal(3, (await OutboundAsync(c)).Count);
        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
    }

    [Fact]
    public async Task Marketing_email_has_list_unsubscribe_headers()
    {
        var c = await SetupAsync();
        await CustomerAsync(c.TenantId, "Hed", "Ders", "hed@customer.example", stage: LifecycleStage.Customer);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        await RunJobAsync(c, id, Daytime);
        var message = Assert.Single(await OutboundAsync(c));

        var email = new CapturingEmail();
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Equal(SendOutcome.Sent, await Messages(c, Daytime, email).SendQueuedAsync(db, message.Id, Ct));
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        var sent = Assert.Single(email.Sent);
        Assert.NotNull(sent.Headers);
        Assert.Equal($"<{message.ListUnsubscribeUrl}>", sent.Headers!["List-Unsubscribe"]);
        Assert.Equal("List-Unsubscribe=One-Click", sent.Headers["List-Unsubscribe-Post"]);
        Assert.StartsWith(PublicBaseUrl + "/u/v1.", message.ListUnsubscribeUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("hed@customer.example", sent.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Email_campaign_requires_postal_address()
    {
        // Fix round 1 (I1): CAN-SPAM. No PostalAddress on the rooftop or the tenant → an email campaign cannot be scheduled.
        var c = await SetupAsync(postalAddress: false);
        await EmailCustomersAsync(c.TenantId, 2);
        var email = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        var problem = await ProblemAsync(await ScheduleAsync(c, email, DateTime.UtcNow), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("rooftopId", out _));
        Assert.Equal(CampaignStatus.Draft, (await CampaignAsync(c, email)).Status);
        Assert.Empty(await JobsAsync(c, email));

        // SMS carries no postal address: it schedules.
        var sms = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"), sms: true);
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, sms, DateTime.UtcNow)).StatusCode);

        // A tenant-wide row is enough.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            db.Add(new TenantSetting { TenantId = c.TenantId, Key = CampaignSendJobHandler.PostalAddressKey, Value = PostalAddress });
            await db.SaveChangesAsync();
            await _api.Services.GetRequiredService<ITenantSettingsCache>().InvalidateAsync(c.TenantId, Ct);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, email, DateTime.UtcNow)).StatusCode);
    }

    [Fact]
    public async Task Send_job_cancels_email_campaign_without_postal_address()
    {
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 2);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        var withoutAddress = new Dictionary<string, string>(c.Settings, StringComparer.Ordinal);
        withoutAddress.Remove(CampaignSendJobHandler.PostalAddressKey);
        var due = await JobsAsync(c, id);

        // The address was removed after scheduling: nothing is sent, the campaign is cancelled and the job not re-armed.
        await RunJobAsync(c, id, Daytime, settingsOverride: withoutAddress);

        Assert.Equal(CampaignStatus.Cancelled, (await CampaignAsync(c, id)).Status);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Empty(await OutboundAsync(c));
        Assert.Equal(due, await JobsAsync(c, id));
    }

    [Fact]
    public async Task Email_campaign_requires_unsubscribe_signing_key()
    {
        // Fix round 1 (M1): without a signing key no unsubscribe link can be made, so scheduling an email campaign is a 400 whose message
        // names the setting (never a value), instead of a job that throws on every run.
        await using var keyless = _api.WithWebHostBuilder(b => b.UseSetting(UnsubscribeOptions.SigningKeyKey, ""));
        HttpClient NewClient() => keyless.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        });
        var c = await SetupAsync(newClient: NewClient);
        await EmailCustomersAsync(c.TenantId, 1);
        var email = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        var problem = await ProblemAsync(await ScheduleAsync(c, email, DateTime.UtcNow), HttpStatusCode.BadRequest, ValidationFailed);
        var message = problem.GetProperty("errors").GetProperty("unsubscribe").GetString();
        Assert.Contains(UnsubscribeOptions.SigningKeyKey, message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiFactory.UnsubscribeSigningKey, problem.ToString(), StringComparison.Ordinal);
        var sms = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"), sms: true);
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, sms, DateTime.UtcNow)).StatusCode);

        // The job guards it too: a key missing at send time cancels the campaign instead of throwing.
        var c2 = await SetupAsync();
        await EmailCustomersAsync(c2.TenantId, 1);
        var id = await CreateOkAsync(c2, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c2, id);
        await RunJobAsync(c2, id, Daytime, tokens: Tokens(key: null));
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignAsync(c2, id)).Status);
        Assert.Empty(await SendsAsync(c2, id));
        Assert.Empty(await OutboundAsync(c2));
    }

    [Fact]
    public async Task Batch_stops_at_its_time_budget()
    {
        // Fix round 1 (I2): a run stops sending once its time budget is spent (always after at least one recipient) and comes back in 1 s,
        // so a slow batch never overruns the scheduler's lease. 200 stays the most per run.
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 3);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);
        var tight = CampaignSendOptions.From(Config(("Crm:Campaigns:BatchTimeBudget", "00:00:00.0000001")));
        Assert.Equal(TimeSpan.FromTicks(1), tight.BatchTimeBudget);
        Assert.Equal(TimeSpan.FromSeconds(20), CampaignSendOptions.From(Config()).BatchTimeBudget);
        foreach (var bad in new[] { "00:00:00", "-00:00:01", "soon", "01:00:00" })
        {
            var e = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(Config(("Crm:Campaigns:BatchTimeBudget", bad))));
            Assert.Contains("'Crm:Campaigns:BatchTimeBudget'", e.Message, StringComparison.Ordinal);
        }

        for (var run = 1; run <= 3; run++)
        {
            var now = Daytime.AddSeconds(run);
            await RunJobAsync(c, id, now, options: tight);
            Assert.Equal(run, (await SendsAsync(c, id)).Count);
            Assert.Equal(run, (await OutboundAsync(c)).Count);
            if (run < 3)
            {
                Assert.Equal(CampaignStatus.Sending, (await CampaignAsync(c, id)).Status);
                Assert.Equal([now.AddSeconds(1)], await JobsAsync(c, id));
            }
        }

        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
    }

    [Fact]
    public async Task Email_template_too_long_for_footer_400()
    {
        // Fix round 1 (M5): the body plus the worst-case footer (longest link, postal address) must fit MaxEmailLength.
        var c = await SetupAsync(emailBodyLength: TemplateRenderer.MaxEmailLength - 100);
        await EmailCustomersAsync(c.TenantId, 1);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        var problem = await ProblemAsync(await ScheduleAsync(c, id, DateTime.UtcNow), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("messageTemplateId", out _));
        Assert.Equal(CampaignStatus.Draft, (await CampaignAsync(c, id)).Status);

        // With room for the footer it schedules.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<MessageTemplate>().Where(t => t.Id == c.EmailTemplateId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Body, new string('x', TemplateRenderer.MaxEmailLength - 1000)));
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow)).StatusCode);
    }

    [Fact]
    public async Task Changes_need_if_match_and_rooftop_in_scope()
    {
        // Fix round 1 (M8): 428 without If-Match on schedule, cancel and delete; a PATCH moving the campaign out of scope is 404.
        var c = await SetupAsync(groupWide: false);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ProblemAsync(await SendAsync(c, HttpMethod.Post, $"/api/campaigns/{id}/schedule", new { scheduledAt = DateTime.UtcNow }, null),
            HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await SendAsync(c, HttpMethod.Post, $"/api/campaigns/{id}/cancel", null, null), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await SendAsync(c, HttpMethod.Delete, $"/api/campaigns/{id}", null, null), HttpStatusCode.PreconditionRequired, PreconditionRequired);

        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{id}", new { rooftopId = c.B }, null, current: true), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(c.A, (await CampaignAsync(c, id)).RooftopId);
        Assert.Equal(CampaignStatus.Draft, (await CampaignAsync(c, id)).Status);
    }

    [Fact]
    public async Task Patch_of_scheduled_email_campaign_rechecks_email_rules()
    {
        // Fix round 2: an edit of a Scheduled email campaign runs the schedule-time email checks. Rooftop B has no postal address.
        var c = await SetupAsync();
        await CrmTestData.GrantAsync(Sql, c.TenantId, c.User.UserId, ["campaign.manage"], c.B);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddDays(1))).StatusCode);

        var problem = await ProblemAsync(await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{id}", new { rooftopId = c.B }, null, current: true),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("rooftopId", out _));
        Assert.Equal((c.A, CampaignStatus.Scheduled), ((await CampaignAsync(c, id)).RooftopId, (await CampaignAsync(c, id)).Status));

        // A Draft may move there (it is checked when it is scheduled), and an SMS campaign needs no address.
        var draft = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{draft}", new { rooftopId = c.B }, null, current: true)).StatusCode);
        var sms = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"), sms: true);
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, sms, DateTime.UtcNow.AddDays(1))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{sms}", new { rooftopId = c.B }, null, current: true)).StatusCode);
    }

    // ---------------------------------------------------------------- unsubscribe

    private async Task<(Guid TenantId, Guid CustomerId, Guid EmailId, string Address)> EmailRowAsync()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Unsub");
        var address = $"una{Guid.NewGuid():N}@customer.example";
        var customerId = await CustomerAsync(tenantId, "Una", "Subscriber", address);
        var emailId = await ReadAsync(tenantId, db => db.Set<CustomerEmail>().Where(e => e.CustomerId == customerId).Select(e => e.Id).SingleAsync());
        return (tenantId, customerId, emailId, address);
    }

    private Task<List<ContactConsent>> EmailConsentsAsync(Guid tenantId, string address) =>
        ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().Where(x => x.Channel == ContactChannel.Email && x.ContactPoint == address).ToListAsync());

    private static async Task<string> PageAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        return body;
    }

    [Fact]
    public async Task Unsubscribe_link_opts_out_and_is_idempotent()
    {
        var (tenantId, customerId, emailId, address) = await EmailRowAsync();
        var token = Tokens().Issue(tenantId, emailId);
        Assert.StartsWith("v1.", token, StringComparison.Ordinal);
        var anonymous = _api.NewClient();

        var response = await anonymous.GetAsync($"/u/{token}");
        var page = await PageAsync(response, HttpStatusCode.OK);
        // The URL is a bearer token: the page is never cached and sends no referrer (fix round 1, M8).
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.DoesNotContain(address, page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Una", page, StringComparison.Ordinal);
        var optOut = Assert.Single(await EmailConsentsAsync(tenantId, address));
        Assert.Equal((ConsentStatus.OptOut, UnsubscribeService.Source, customerId), (optOut.Status, optOut.Source, optOut.CustomerId));

        // Again (GET, or the RFC 8058 one-click POST without any antiforgery token): the same page, no second row.
        Assert.Equal(page, await PageAsync(await anonymous.GetAsync($"/u/{token}"), HttpStatusCode.OK));
        await PageAsync(await anonymous.PostAsync($"/u/{token}", new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")])), HttpStatusCode.OK);
        Assert.Single(await EmailConsentsAsync(tenantId, address));
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Closed)]
    public async Task Unsubscribe_link_works_while_the_dealer_is_inactive(TenantStatus status)
    {
        // Final review C1: an unsubscribe never depends on the account status.
        var (tenantId, customerId, emailId, address) = await EmailRowAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, status);
        var token = Tokens().Issue(tenantId, emailId);

        await PageAsync(await _api.NewClient().GetAsync($"/u/{token}"), HttpStatusCode.OK);
        var optOut = Assert.Single(await EmailConsentsAsync(tenantId, address));
        Assert.Equal((ConsentStatus.OptOut, UnsubscribeService.Source, customerId), (optOut.Status, optOut.Source, optOut.CustomerId));
        await PageAsync(await _api.NewClient().PostAsync($"/u/{token}", new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")])), HttpStatusCode.OK);
        Assert.Single(await EmailConsentsAsync(tenantId, address));
    }

    [Fact]
    public async Task Unsubscribe_one_click_post_opts_out()
    {
        var (tenantId, _, emailId, address) = await EmailRowAsync();
        var response = await _api.NewClient().PostAsync($"/u/{Tokens().Issue(tenantId, emailId)}",
            new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]));
        await PageAsync(response, HttpStatusCode.OK);
        Assert.Equal(ConsentStatus.OptOut, Assert.Single(await EmailConsentsAsync(tenantId, address)).Status);
    }

    [Fact]
    public async Task Tampered_unsubscribe_token_400()
    {
        var (tenantId, _, emailId, address) = await EmailRowAsync();
        var token = Tokens().Issue(tenantId, emailId);
        var anonymous = _api.NewClient();
        var flipped = token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];
        var otherKey = Tokens("another-test-only-unsubscribe-key-0123456789").Issue(tenantId, emailId);
        foreach (var bad in new[] { flipped, "abc", "v2." + token[3..], token[3..], otherKey, "v1." + new string('A', 86), "v1.!!!" })
        {
            var page = await PageAsync(await anonymous.GetAsync($"/u/{Uri.EscapeDataString(bad)}"), HttpStatusCode.BadRequest);
            Assert.DoesNotContain(address, page, StringComparison.OrdinalIgnoreCase);
        }

        await PageAsync(await anonymous.PostAsync($"/u/{flipped}", null), HttpStatusCode.BadRequest);
        Assert.Empty(await EmailConsentsAsync(tenantId, address));
    }

    [Fact]
    public async Task Unsubscribe_for_missing_email_row_shows_confirmation()
    {
        var (tenantId, _, emailId, address) = await EmailRowAsync();
        var anonymous = _api.NewClient();
        var real = await PageAsync(await anonymous.GetAsync($"/u/{Tokens().Issue(tenantId, emailId)}"), HttpStatusCode.OK);

        var missing = await PageAsync(await anonymous.GetAsync($"/u/{Tokens().Issue(tenantId, Guid.NewGuid())}"), HttpStatusCode.OK);
        var unknownTenant = await PageAsync(await anonymous.GetAsync($"/u/{Tokens().Issue(Guid.NewGuid(), emailId)}"), HttpStatusCode.OK);

        Assert.Equal(real, missing);
        Assert.Equal(real, unknownTenant);
        Assert.Single(await EmailConsentsAsync(tenantId, address));
    }

    [Fact]
    public async Task Unsubscribe_token_cannot_reach_another_tenants_row()
    {
        // Fix round 1 (M8): tenant A's id with tenant B's real email row id, validly signed. The context is opened as A, so RLS hides
        // B's row: the same confirmation page, and nothing is written for either tenant.
        var (tenantA, _, emailA, addressA) = await EmailRowAsync();
        var (tenantB, _, emailB, addressB) = await EmailRowAsync();
        var anonymous = _api.NewClient();
        var real = await PageAsync(await anonymous.GetAsync($"/u/{Tokens().Issue(tenantA, emailA)}"), HttpStatusCode.OK);
        Assert.Single(await EmailConsentsAsync(tenantA, addressA));

        var crossed = await PageAsync(await anonymous.GetAsync($"/u/{Tokens().Issue(tenantA, emailB)}"), HttpStatusCode.OK);

        Assert.Equal(real, crossed);
        Assert.Empty(await EmailConsentsAsync(tenantB, addressB));
        Assert.Empty(await EmailConsentsAsync(tenantA, addressB));
        Assert.Single(await EmailConsentsAsync(tenantA, addressA));
    }

    [Fact]
    public async Task Unsubscribe_shared_address_credits_the_rows_customer()
    {
        // Fix round 1 (M3): two customers share an address. The opt-out, the enrollment stop and the timeline note go to the customer
        // whose email row the link was issued for (CustomerMatcher would give none for a shared address).
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Shared");
        var address = $"family{Guid.NewGuid():N}@customer.example";
        var parent = await CustomerAsync(tenantId, "Pam", "Parent", address);
        var child = await CustomerAsync(tenantId, "Kit", "Child", address);
        var childEmail = await ReadAsync(tenantId, db => db.Set<CustomerEmail>().Where(e => e.CustomerId == child).Select(e => e.Id).SingleAsync());
        // Each has a lead in an active sales process (fix round 2: the stop goes to the row's customer only).
        var enrollments = new Dictionary<Guid, Guid>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var process = new SalesProcess { TenantId = tenantId, Name = "P" + Guid.NewGuid().ToString("N")[..8] };
            var source = new LeadSource { TenantId = tenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
            db.AddRange(process, source);
            // An automated step is pending (an all-manual enrollment has nothing to pause and stays Active).
            var step = new SalesProcessStep { TenantId = tenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Email, OffsetMinutes = 60, AutoSend = true };
            db.Add(step);
            var rooftop = await db.Set<Rooftop>().Select(r => r.Id).FirstAsync();
            foreach (var customer in new[] { parent, child })
            {
                var lead = new Lead
                {
                    TenantId = tenantId, RooftopId = rooftop, CustomerId = customer, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.Working,
                    ReceivedAt = DateTime.UtcNow.AddHours(-1),
                };
                db.Add(lead); // assigns its id
                var enrollment = new ProcessEnrollment
                {
                    TenantId = tenantId, SalesProcessId = process.Id, LeadId = lead.Id, Status = EnrollmentStatus.Active, EnrolledAt = DateTime.UtcNow.AddHours(-1),
                    CurrentStepId = step.Id, CurrentStepDueAt = DateTime.UtcNow.AddHours(1),
                };
                db.Add(enrollment);
                enrollments[customer] = enrollment.Id;
            }

            await db.SaveChangesAsync();
        }

        await PageAsync(await _api.NewClient().GetAsync($"/u/{Tokens().Issue(tenantId, childEmail)}"), HttpStatusCode.OK);

        var optOut = Assert.Single(await EmailConsentsAsync(tenantId, address));
        Assert.Equal((ConsentStatus.OptOut, (Guid?)child), (optOut.Status, optOut.CustomerId));
        var notes = await ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking().Where(a => a.Outcome == InboundMessageService.OptOutNoteOutcome)
            .Select(a => a.CustomerId).ToListAsync());
        Assert.Equal([(Guid?)child], notes);
        Assert.DoesNotContain((Guid?)parent, notes);
        var states = await ReadAsync(tenantId, db => db.Set<ProcessEnrollment>().AsNoTracking().ToDictionaryAsync(e => e.Id, e => new { e.Status, e.StopReason }));
        Assert.Equal((EnrollmentStatus.Paused, EnrollmentStopReasons.OptedOut), (states[enrollments[child]].Status, states[enrollments[child]].StopReason));
        Assert.Equal(EnrollmentStatus.Active, states[enrollments[parent]].Status);
    }

    [Fact]
    public async Task Unsubscribe_key_rotation_accepts_previous_key()
    {
        const string newKey = "rotated-test-only-unsubscribe-key-0123456789abcdef";
        var (tenantId, _, emailId, address) = await EmailRowAsync();

        // Issued with the current key; verified with it, or with it as the previous key after a rotation; never by an unrelated key.
        var oldToken = Tokens().Issue(tenantId, emailId);
        Assert.True(Tokens(newKey, ApiFactory.UnsubscribeSigningKey).TryVerify(oldToken, out _, out _));
        Assert.False(Tokens(newKey).TryVerify(oldToken, out _, out _));
        var newToken = Tokens(newKey, ApiFactory.UnsubscribeSigningKey).Issue(tenantId, emailId);
        Assert.True(Tokens(newKey).TryVerify(newToken, out _, out _));
        Assert.False(Tokens().TryVerify(newToken, out _, out _));

        await using var rotated = _api.WithWebHostBuilder(b => b
            .UseSetting(UnsubscribeOptions.SigningKeyKey, newKey)
            .UseSetting(UnsubscribeOptions.PreviousSigningKeyKey, ApiFactory.UnsubscribeSigningKey));
        var client = rotated.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await PageAsync(await client.GetAsync($"/u/{oldToken}"), HttpStatusCode.OK);
        await PageAsync(await client.GetAsync($"/u/{Tokens("unrelated-test-only-unsubscribe-key-0123456789").Issue(tenantId, emailId)}"), HttpStatusCode.BadRequest);
        Assert.Single(await EmailConsentsAsync(tenantId, address));
    }

    // ---------------------------------------------------------------- API

    [Fact]
    public async Task Campaign_requires_campaign_manage()
    {
        var c = await SetupAsync(["lead.read", "customer.read"]);
        await ProblemAsync(await CreateAsync(c, Definition("hasEmail", "eq", true)), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await c.User.Client.GetAsync("/api/campaigns"), HttpStatusCode.Forbidden, Forbidden);

        // campaign.manage at rooftop B only: rooftop A's campaigns are not found, and none can be made there.
        var manager = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, manager.UserId, ["campaign.manage"], c.A);
        var atA = await JsonAsync(await CreateAsync(c, Definition("hasEmail", "eq", true), as_: manager), HttpStatusCode.Created);
        var other = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, other.UserId, ["campaign.manage"], c.B);
        var id = atA.GetProperty("id").GetGuid();
        await ProblemAsync(await CreateAsync(c, Definition("hasEmail", "eq", true), as_: other), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await other.Client.GetAsync($"/api/campaigns/{id}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await other.Client.PostAsync($"/api/campaigns/{id}/preview", null), HttpStatusCode.NotFound, NotFound);
        var list = await JsonAsync(await other.Client.GetAsync("/api/campaigns"), HttpStatusCode.OK);
        Assert.Equal(0, list.GetProperty("total").GetInt32());
        list = await JsonAsync(await manager.Client.GetAsync("/api/campaigns"), HttpStatusCode.OK);
        Assert.Equal(id, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        await ProblemAsync(await other.Client.GetAsync($"/api/campaigns?rooftopId={c.A}"), HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task Campaign_lifecycle_conflicts()
    {
        var c = await SetupAsync();
        await EmailCustomersAsync(c.TenantId, 2);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        var path = $"/api/campaigns/{id}";

        // PATCH: If-Match required (428) and current (412).
        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, path, new { name = "Renamed" }, null), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, path, new { name = "Renamed" }, "\"AAAAAAAAB9E=\""), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, path, new { name = "Renamed" }, null, current: true)).StatusCode);
        Assert.Equal("Renamed", (await CampaignAsync(c, id)).Name);

        // Cancel needs Scheduled or Sending.
        await ProblemAsync(await CancelAsync(c, id), HttpStatusCode.Conflict, InvalidStatus);

        // Schedule; scheduling again moves the job; a past time means now.
        var later = DateTime.UtcNow.AddDays(3);
        later = new DateTime(later.Year, later.Month, later.Day, later.Hour, 0, 0, DateTimeKind.Utc);
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, later)).StatusCode);
        Assert.Equal((CampaignStatus.Scheduled, (DateTime?)later), ((await CampaignAsync(c, id)).Status, (await CampaignAsync(c, id)).ScheduledAt));
        Assert.Equal([later], await JobsAsync(c, id));
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, later.AddDays(1))).StatusCode);
        Assert.Equal([later.AddDays(1)], await JobsAsync(c, id));
        var before = DateTime.UtcNow.AddSeconds(-1);
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).StatusCode);
        var due = Assert.Single(await JobsAsync(c, id));
        Assert.InRange(due, before, DateTime.UtcNow.AddSeconds(1));

        // Editable while Scheduled.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, path, new { name = "Still editable" }, null, current: true)).StatusCode);

        // Sent (two recipients, one batch): no edits, no rescheduling, no cancel.
        await RunJobAsync(c, id, Daytime);
        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, path, new { name = "Too late" }, null, current: true), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await ScheduleAsync(c, id, later), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await CancelAsync(c, id), HttpStatusCode.Conflict, InvalidStatus);

        // Sending: no edits, no rescheduling, no delete; cancel works once, then the cancelled campaign can only be deleted.
        var sending = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, sending);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Campaign>().Where(x => x.Id == sending).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, CampaignStatus.Sending));
        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{sending}", new { name = "No" }, null, current: true), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await ScheduleAsync(c, sending, later), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await SendAsync(c, HttpMethod.Delete, $"/api/campaigns/{sending}", null, null, current: true), HttpStatusCode.Conflict, InvalidStatus);
        Assert.Equal(HttpStatusCode.NoContent, (await CancelAsync(c, sending)).StatusCode);
        Assert.Empty(await JobsAsync(c, sending));
        await ProblemAsync(await CancelAsync(c, sending), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await ScheduleAsync(c, sending, later), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{sending}", new { name = "No" }, null, current: true), HttpStatusCode.Conflict, InvalidStatus);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/campaigns/{sending}", null, null, current: true)).StatusCode);
        await ProblemAsync(await c.User.Client.GetAsync($"/api/campaigns/{sending}"), HttpStatusCode.NotFound, NotFound);

        // Schedule needs a segment and a template (400), and an SMS/email template at create.
        var noSegment = await CreateOkAsync(c);
        await ProblemAsync(await ScheduleAsync(c, noSegment, later), HttpStatusCode.BadRequest, ValidationFailed);
        var noTemplate = await JsonAsync(await CreateAsync(c, Definition("hasEmail", "eq", true), template: false), HttpStatusCode.Created);
        await ProblemAsync(await ScheduleAsync(c, noTemplate.GetProperty("id").GetGuid(), later), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await c.User.Client.PostAsJsonAsync("/api/campaigns", new { name = "X", type = "Nope", rooftopId = c.A }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await c.User.Client.PostAsJsonAsync("/api/campaigns", new { name = "X", type = "Other", rooftopId = c.A, messageTemplateId = Guid.NewGuid() }),
            HttpStatusCode.BadRequest, ValidationFailed);
    }

    // ---------------------------------------------------------------- audience scope (user decision U8) and shared contacts (M8)

    private async Task<(Guid AtA, Guid AtB, Guid Unassigned)> ScopedCustomersAsync(Ctx c)
    {
        var atA = await CustomerAsync(c.TenantId, "Ann", "AtA", $"a{Guid.NewGuid():N}@customer.example", stage: LifecycleStage.Customer, rooftopId: c.A);
        var atB = await CustomerAsync(c.TenantId, "Bob", "AtB", $"b{Guid.NewGuid():N}@customer.example", stage: LifecycleStage.Customer, rooftopId: c.B);
        var none = await CustomerAsync(c.TenantId, "Nia", "Nowhere", $"n{Guid.NewGuid():N}@customer.example", stage: LifecycleStage.Customer);
        return (atA, atB, none);
    }

    private Task<List<Guid>> AudienceAsync(Ctx c, Guid id) =>
        ReadAsync(c.TenantId, db => db.Set<CampaignAudience>().Where(a => a.CampaignId == id).Select(a => a.CustomerId).ToListAsync());

    [Fact]
    public async Task Rooftop_manager_reaches_only_their_rooftops_customers_in_preview_and_send()
    {
        var c = await SetupAsync(groupWide: false);
        var (atA, _, _) = await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));

        var preview = await JsonAsync(await c.User.Client.PostAsync($"/api/campaigns/{id}/preview", null), HttpStatusCode.OK);
        Assert.Equal(1, preview.GetProperty("count").GetInt32());
        Assert.Equal(atA, Assert.Single(preview.GetProperty("sample").EnumerateArray()).GetProperty("id").GetGuid());

        await ScheduleNowAsync(c, id);
        var campaign = await CampaignAsync(c, id);
        Assert.Equal((false, (Guid?)c.User.UserId), (campaign.AudienceAllRooftops, campaign.AudienceScopedBy));
        await RunJobAsync(c, id, Daytime);
        Assert.Equal([atA], await AudienceAsync(c, id));
        Assert.Equal([atA], (await SendsAsync(c, id)).Select(x => x.CustomerId));
    }

    [Fact]
    public async Task Group_wide_manager_reaches_every_customer_including_unassigned()
    {
        var c = await SetupAsync();
        var (atA, atB, none) = await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));

        Assert.Equal(3, (await JsonAsync(await c.User.Client.PostAsync($"/api/campaigns/{id}/preview", null), HttpStatusCode.OK)).GetProperty("count").GetInt32());
        await ScheduleNowAsync(c, id);
        Assert.True((await CampaignAsync(c, id)).AudienceAllRooftops);
        await RunJobAsync(c, id, Daytime);
        Assert.Equal(new[] { atA, atB, none }.Order(), (await AudienceAsync(c, id)).Order());
    }

    [Fact]
    public async Task Scheduling_at_a_rooftop_without_campaign_manage_is_404()
    {
        var c = await SetupAsync();
        var atB = await JsonAsync(await CreateAsync(c, Definition("lifecycleStage", "eq", "Customer"), rooftopId: c.B), HttpStatusCode.Created);
        var id = atB.GetProperty("id").GetGuid();
        var etag = await ETagAsync(c, id);
        var managerAtA = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, managerAtA.UserId, ["campaign.manage"], c.A);

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/campaigns/{id}/schedule") { Content = JsonContent.Create(new { scheduledAt = DateTime.UtcNow }) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        await ProblemAsync(await managerAtA.Client.SendAsync(request), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(CampaignStatus.Draft, (await CampaignAsync(c, id)).Status);
    }

    [Fact]
    public async Task Reschedule_or_edit_after_a_permission_change_narrows_the_scope()
    {
        var c = await SetupAsync();
        var (atA, _, _) = await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddDays(1))).StatusCode);
        Assert.True((await CampaignAsync(c, id)).AudienceAllRooftops);

        // campaign.manage at rooftop B is revoked.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<UserRooftopRole>().Where(r => r.UserId == c.User.UserId && r.RooftopId == c.B).ExecuteDeleteAsync();
        await _api.Services.GetRequiredService<DealerPlatform.Api.Authorization.PermissionCache>().InvalidateAsync(c.TenantId, c.User.UserId);

        // An edit while Scheduled recomputes it...
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{id}", new { name = "Spring v2" }, null, current: true)).StatusCode);
        var edited = await CampaignAsync(c, id);
        Assert.False(edited.AudienceAllRooftops);
        Assert.Equal(JsonSerializer.Serialize(new[] { c.A }), edited.AudienceRooftopIdsJson);

        // ...and so does a reschedule; the send reaches rooftop A's customer only.
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddHours(-1))).StatusCode);
        Assert.False((await CampaignAsync(c, id)).AudienceAllRooftops);
        await RunJobAsync(c, id, Daytime);
        Assert.Equal([atA], await AudienceAsync(c, id));
    }

    [Fact]
    public async Task Customers_sharing_an_address_get_one_send_across_batches()
    {
        var c = await SetupAsync();
        var shared = $"family{Guid.NewGuid():N}@customer.example";
        var first = await CustomerAsync(c.TenantId, "Pat", "One", shared, stage: LifecycleStage.Customer);
        var second = await CustomerAsync(c.TenantId, "Sam", "Two", shared, stage: LifecycleStage.Customer);
        var own = await CustomerAsync(c.TenantId, "Lee", "Three", $"own{Guid.NewGuid():N}@customer.example", stage: LifecycleStage.Customer);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await ScheduleNowAsync(c, id);

        // One recipient per run: the duplicate is caught in a later batch than the first send to that address.
        var tight = CampaignSendOptions.From(Config(("Crm:Campaigns:BatchTimeBudget", "00:00:00.0000001")));
        for (var run = 1; run <= 3; run++)
            await RunJobAsync(c, id, Daytime.AddSeconds(run), options: tight);

        Assert.Equal(CampaignStatus.Sent, (await CampaignAsync(c, id)).Status);
        var sends = await SendsAsync(c, id);
        Assert.Equal(3, sends.Count);
        Assert.Equal(2, sends.Count(x => x.Status == CampaignSendStatus.Sent));
        var skipped = Assert.Single(sends, x => x.Status == CampaignSendStatus.Skipped);
        Assert.Equal(CampaignSendJobHandler.DuplicateContactReason, skipped.Error);
        Assert.Contains(skipped.CustomerId, new[] { first, second });
        Assert.Contains(sends, x => x.CustomerId == own && x.Status == CampaignSendStatus.Sent);
        Assert.Single(await OutboundAsync(c), m => m.ToAddress == shared);
        Assert.All(sends.Where(x => x.Status == CampaignSendStatus.Sent), x => Assert.Matches("^[0-9a-f]{64}$", x.ContactHash!));
    }

    // ---------------------------------------------------------------- the tenant's CampaignAudienceScope setting (U8 amendment)

    private async Task SetAudienceSettingAsync(Ctx c, string? value)
    {
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, c.TenantId))
            await Db.ExecAsync(admin, "DELETE platform.TenantSetting WHERE TenantId = @t AND [Key] = @k", ("@t", c.TenantId), ("@k", AudienceScope.SettingKey));
        if (value is not null)
        {
            await using var db = TenantScope.Create(Sql, c.TenantId);
            db.Add(new TenantSetting { TenantId = c.TenantId, Key = AudienceScope.SettingKey, Value = value });
            await db.SaveChangesAsync();
        }

        await _api.Services.GetRequiredService<ITenantSettingsCache>().InvalidateAsync(c.TenantId, Ct);
    }

    private static async Task<int> PreviewCountAsync(Ctx c, Guid id) =>
        (await JsonAsync(await c.User.Client.PostAsync($"/api/campaigns/{id}/preview", null), HttpStatusCode.OK)).GetProperty("count").GetInt32();

    [Fact]
    public async Task Group_setting_lets_a_rooftop_manager_reach_every_customer()
    {
        var c = await SetupAsync(groupWide: false);
        var (atA, atB, none) = await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        Assert.Equal(1, await PreviewCountAsync(c, id)); // unset = OwnStores

        await SetAudienceSettingAsync(c, AudienceScope.Group);
        Assert.Equal(3, await PreviewCountAsync(c, id));
        await ScheduleNowAsync(c, id);
        Assert.True((await CampaignAsync(c, id)).AudienceAllRooftops);
        await RunJobAsync(c, id, Daytime);
        Assert.Equal(new[] { atA, atB, none }.Order(), (await AudienceAsync(c, id)).Order());
    }

    [Fact]
    public async Task Switching_the_setting_applies_at_the_next_schedule_or_edit()
    {
        var c = await SetupAsync(groupWide: false);
        await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddDays(1))).StatusCode);
        Assert.False((await CampaignAsync(c, id)).AudienceAllRooftops);

        await SetAudienceSettingAsync(c, AudienceScope.Group);
        Assert.False((await CampaignAsync(c, id)).AudienceAllRooftops); // not before the next schedule or edit
        Assert.Equal(HttpStatusCode.NoContent, (await ScheduleAsync(c, id, DateTime.UtcNow.AddDays(1))).StatusCode);
        Assert.True((await CampaignAsync(c, id)).AudienceAllRooftops);

        await SetAudienceSettingAsync(c, AudienceScope.OwnStores);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Patch, $"/api/campaigns/{id}", new { name = "Narrow" }, null, current: true)).StatusCode);
        var narrowed = await CampaignAsync(c, id);
        Assert.Equal((false, JsonSerializer.Serialize(new[] { c.A })), (narrowed.AudienceAllRooftops, narrowed.AudienceRooftopIdsJson));
    }

    [Fact]
    public async Task Unknown_setting_value_is_own_stores_and_logs_only_the_key()
    {
        var c = await SetupAsync(groupWide: false);
        await ScopedCustomersAsync(c);
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        await SetAudienceSettingAsync(c, "EveryoneZq7");
        Assert.Equal(1, await PreviewCountAsync(c, id));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("EveryoneZq7", StringComparison.Ordinal));
    }

    /// <summary>User decision Q1 fix round 1 (M8): the read model carries <c>gateBlockedSince</c>, null unless the campaign is paused by the gate.</summary>
    [Fact]
    public async Task Get_exposes_gate_blocked_since()
    {
        var c = await SetupAsync();
        var id = await CreateOkAsync(c, Definition("lifecycleStage", "eq", "Customer"));
        var body = await JsonAsync(await c.User.Client.GetAsync($"/api/campaigns/{id}"), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("gateBlockedSince").ValueKind);

        var since = new DateTime(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var campaign = await db.Set<Campaign>().SingleAsync(x => x.Id == id);
            campaign.Status = CampaignStatus.Sending;
            campaign.GateBlockedSince = since;
            await db.SaveChangesAsync();
        }

        body = await JsonAsync(await c.User.Client.GetAsync($"/api/campaigns/{id}"), HttpStatusCode.OK);
        Assert.Equal(since, body.GetProperty("gateBlockedSince").GetDateTime().ToUniversalTime());
    }
}
