using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Tests.Campaigns;

/// <summary>
/// Plan 4 Task 14: SMS campaigns paced to the 10DLC brand's throughput (spec 7.1 "Pacing", 7.9). An SMS run attempts at most
/// min(BatchSize, brand throughput per minute, the dealer's <c>sms.campaignRatePerMinute</c>) recipients, the minimum across the brand units
/// involved, and comes back a minute later; email keeps the Plan 3 cadence.
/// </summary>
[Collection("platform")]
public sealed class CampaignPacingTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private const string PostalAddress = "1 Main St, Springfield, IL 62701";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York: inside the 08:00-21:00 window, later than any real clock during a run.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings(IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> rooftops)
        : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, values, [], rooftops));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed class NullSms : ISmsProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) =>
            Task.FromResult(new ProviderSendResult("s-" + Guid.NewGuid()));
    }

    private sealed class NullEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            Task.FromResult(new ProviderSendResult("e-" + Guid.NewGuid()));
    }

    /// <summary>Collects log entries (level, message, structured values), for the Warning and no-PII checks.</summary>
    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, IReadOnlyList<KeyValuePair<string, object?>> Values)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception), state as IReadOnlyList<KeyValuePair<string, object?>> ?? []));
        }
    }

    // ---------------------------------------------------------------- setup

    private sealed record Ctx(Guid TenantId, Guid A, Guid B, Guid SmsTemplateId, Guid EmailTemplateId);

    /// <summary>A tenant (Eastern) with rooftops A and B, messaging enabled and live (the group's SmsBrand unit), crm senders at A, and templates.</summary>
    private async Task<Ctx> SetupAsync()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Pace");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        Guid sms, email;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = Eastern });
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = CampaignSendJobHandler.PostalAddressKey, Value = PostalAddress });
            var smsTemplate = new MessageTemplate { TenantId = tenantId, Name = "Pace SMS", Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}}, service specials!" };
            var emailTemplate = new MessageTemplate { TenantId = tenantId, Name = "Pace email", Channel = ContactChannel.Email, Subject = "Specials", Body = "<p>Specials!</p>" };
            db.AddRange(smsTemplate, emailTemplate);
            await db.SaveChangesAsync();
            (sms, email) = (smsTemplate.Id, emailTemplate.Id);
        }

        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture), "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        return new Ctx(tenantId, a, b, sms, email);
    }

    /// <summary>
    /// <paramref name="count"/> customers of <paramref name="rooftopId"/> with a unique fictional mobile each (written SMS opt-in unless
    /// <paramref name="consent"/> is false) or, with <paramref name="email"/>, an address each.
    /// </summary>
    private async Task<List<Guid>> CustomersAsync(Guid tenantId, int count, Guid? rooftopId = null, bool consent = true, bool email = false)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var first = Random.Shared.Next(2_000_000, 9_000_000);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var customer = new Customer
            {
                TenantId = tenantId, Type = CustomerType.Individual, FirstName = "P" + i.ToString("D3", CultureInfo.InvariantCulture), LastName = "Pace",
                LifecycleStage = LifecycleStage.Customer, PrimaryRooftopId = rooftopId,
            };
            db.Add(customer);
            if (email)
                db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = $"p{i}-{Guid.NewGuid():N}@customer.example", Label = ContactLabel.Home, IsPrimary = true });
            else
            {
                var phone = "+1555" + (first + i).ToString(CultureInfo.InvariantCulture);
                db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = phone, Label = ContactLabel.Mobile, IsPrimary = true });
                if (consent)
                    db.Add(new ContactConsent
                    {
                        TenantId = tenantId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn, Source = "test",
                        Basis = ConsentBasis.Written, EvidenceRef = "form:test", CapturedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    });
            }
            ids.Add(customer.Id);
        }

        await db.SaveChangesAsync();
        return ids;
    }

    /// <summary>A campaign already snapshotted (Sending) at rooftop A (or <paramref name="rooftopId"/>), with <paramref name="audience"/> pending.</summary>
    private async Task<Guid> CampaignAsync(Ctx c, IEnumerable<Guid> audience, bool sms = true, Guid? rooftopId = null)
    {
        var campaign = new Campaign
        {
            TenantId = c.TenantId, RooftopId = rooftopId ?? c.A, Name = "Pace", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
            MessageTemplateId = sms ? c.SmsTemplateId : c.EmailTemplateId, SegmentDefinitionJson = "{\"all\":[]}", AudienceAllRooftops = true,
        };
        await using var db = TenantScope.Create(Sql, c.TenantId);
        db.Add(campaign);
        foreach (var id in audience)
            db.Add(new CampaignAudience { TenantId = c.TenantId, CampaignId = campaign.Id, CustomerId = id });
        await db.SaveChangesAsync();
        return campaign.Id;
    }

    /// <summary>Writes a brand unit's <c>SmsBrand/campaign</c> ConfigJson directly (as the reconciler or an operator would have).</summary>
    private async Task CampaignConfigAsync(Guid tenantId, Guid? unit, string? configJson)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var row = await db.Set<MessagingOnboarding>().SingleOrDefaultAsync(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == unit && o.Step == OnboardingSteps.Campaign);
        if (row is null)
        {
            row = new MessagingOnboarding
            {
                TenantId = tenantId, Track = OnboardingTrack.SmsBrand, RooftopId = unit, Step = OnboardingSteps.Campaign, Status = OnboardingStepStatus.Done,
                ProviderRef = "QEtest-pace", UpdatedByName = "test",
            };
            db.Add(row);
        }
        row.ConfigJson = configJson;
        await db.SaveChangesAsync();
    }

    /// <summary>Makes <paramref name="rooftopId"/> its own brand unit (business-profile Done, as the resolver reads it) or not.</summary>
    private async Task OwnBrandUnitAsync(Guid tenantId, Guid rooftopId, OnboardingStepStatus profileStatus = OnboardingStepStatus.Done)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new MessagingOnboarding
        {
            TenantId = tenantId, Track = OnboardingTrack.SmsBrand, RooftopId = rooftopId, Step = OnboardingSteps.BusinessProfile, Status = profileStatus,
            UpdatedByName = "test",
        });
        await db.SaveChangesAsync();
    }

    private static string Throughput(int perMinute) => JsonSerializer.Serialize(new Dictionary<string, object> { [BrandThroughput.ConfigMember] = perMinute });

    /// <summary>Runs the campaign job as SchedulerHost does (one transaction), at <paramref name="now"/>.</summary>
    private async Task RunJobAsync(
        Ctx c, Guid campaignId, DateTime now, string? dealerRate = null, CampaignSendOptions? options = null, ILogger<CampaignSendJobHandler>? logger = null)
    {
        var time = new FixedTime(now);
        var tenant = new Dictionary<string, string>(StringComparer.Ordinal) { [RooftopClock.SettingKey] = Eastern, [CampaignSendJobHandler.PostalAddressKey] = PostalAddress };
        var rooftops = new Dictionary<Guid, IReadOnlyDictionary<string, string>>();
        if (dealerRate is not null)
            rooftops[c.A] = new Dictionary<string, string>(StringComparer.Ordinal) { [SettingKeys.SmsCampaignRatePerMinute] = dealerRate };
        var settings = new FakeSettings(tenant, rooftops);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail());
        var handler = new CampaignSendJobHandler(messages, CrmTestData.Resolver(settings, time, new NullSms(), new NullEmail()), CrmTestData.Allowance(settings),
            CrmTestData.Tokens(), settings, time, options ?? new CampaignSendOptions(), logger ?? NullLogger<CampaignSendJobHandler>.Instance);
        await using var db = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        await tx.CommitAsync(Ct);
    }

    private async Task<List<CampaignSend>> SendsAsync(Ctx c, Guid campaignId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        return await db.Set<CampaignSend>().AsNoTracking().Where(s => s.CampaignId == campaignId).ToListAsync();
    }

    private async Task<int> MessageCountAsync(Ctx c)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        return await db.Set<Message>().CountAsync();
    }

    private async Task<CampaignStatus> StatusAsync(Ctx c, Guid campaignId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        return await db.Set<Campaign>().Where(x => x.Id == campaignId).Select(x => x.Status).SingleAsync();
    }

    private async Task<List<DateTime>> JobsAsync(Ctx c, Guid campaignId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
            ("@t", c.TenantId), ("@k", CrmEvents.CampaignSendJob), ("@r", campaignId)))
        .Select(r => (DateTime)r[0]!).ToList();

    // ---------------------------------------------------------------- the brief's tests

    [Fact]
    public async Task Sms_batch_limited_to_brand_throughput()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(25));
        // 40 opted in plus 20 without consent: skips count toward the batch too (pacing counts attempts per run).
        var audience = (await CustomersAsync(c.TenantId, 40)).Concat(await CustomersAsync(c.TenantId, 20, consent: false)).ToList();
        var id = await CampaignAsync(c, audience);

        await RunJobAsync(c, id, Daytime);
        Assert.Equal(25, (await SendsAsync(c, id)).Count);
        Assert.Equal([Daytime.AddSeconds(60)], await JobsAsync(c, id));

        await RunJobAsync(c, id, Daytime.AddSeconds(60));
        Assert.Equal(50, (await SendsAsync(c, id)).Count);
        Assert.Equal([Daytime.AddSeconds(120)], await JobsAsync(c, id));

        await RunJobAsync(c, id, Daytime.AddSeconds(120));
        var sends = await SendsAsync(c, id);
        Assert.Equal(60, sends.Count);
        // The skipped ones were attempted like the others, each exactly once.
        Assert.Equal(20, sends.Count(s => s.Status == CampaignSendStatus.Skipped && s.Error == ConsentPolicy.SmsNoOptIn));
        Assert.Equal(40, sends.Count(s => s.Status == CampaignSendStatus.Sent));
        Assert.Equal(audience.Order(), sends.Select(s => s.CustomerId).Order());
        Assert.Equal(CampaignStatus.Sent, await StatusAsync(c, id));

        // Nothing stored: the default 60 per minute, below the batch size.
        var d = await SetupAsync();
        var defaultId = await CampaignAsync(d, await CustomersAsync(d.TenantId, 65));
        await RunJobAsync(d, defaultId, Daytime);
        Assert.Equal(BrandThroughput.Default, (await SendsAsync(d, defaultId)).Count);

        // A lower BatchSize still wins.
        var e = await SetupAsync();
        var smallId = await CampaignAsync(e, await CustomersAsync(e.TenantId, 10));
        await RunJobAsync(e, smallId, Daytime, options: new CampaignSendOptions { BatchSize = 4 });
        Assert.Equal(4, (await SendsAsync(e, smallId)).Count);
    }

    [Fact]
    public async Task Dealer_rate_only_lowers()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(30));
        var id = await CampaignAsync(c, await CustomersAsync(c.TenantId, 80));

        // Lower than the brand's throughput: it lowers the batch.
        await RunJobAsync(c, id, Daytime, dealerRate: "10");
        Assert.Equal(10, (await SendsAsync(c, id)).Count);

        // Higher: clamped to the brand's throughput.
        await RunJobAsync(c, id, Daytime.AddSeconds(60), dealerRate: "500");
        Assert.Equal(40, (await SendsAsync(c, id)).Count);

        // Unusable stored values are ignored (logged by id only), never raising the rate: the brand's 30.
        var logger = new ListLogger<CampaignSendJobHandler>();
        await RunJobAsync(c, id, Daytime.AddSeconds(120), dealerRate: "fast", logger: logger);
        Assert.Equal(70, (await SendsAsync(c, id)).Count);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(id.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("fast", StringComparison.Ordinal));

        await RunJobAsync(c, id, Daytime.AddSeconds(180), dealerRate: "0");
        Assert.Equal(80, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sent, await StatusAsync(c, id));
    }

    [Fact]
    public async Task Email_campaign_cadence_unchanged()
    {
        var c = await SetupAsync();
        // SMS limits set low: none of them touch an email campaign.
        await CampaignConfigAsync(c.TenantId, null, Throughput(5));
        var id = await CampaignAsync(c, await CustomersAsync(c.TenantId, 205, email: true), sms: false);

        await RunJobAsync(c, id, Daytime, dealerRate: "3");
        Assert.Equal(CampaignSendJobHandler.BatchSize, (await SendsAsync(c, id)).Count);
        Assert.Equal([Daytime + CampaignSendJobHandler.NextBatchDelay], await JobsAsync(c, id));
        Assert.Equal(TimeSpan.FromSeconds(1), CampaignSendJobHandler.NextBatchDelay);

        await RunJobAsync(c, id, Daytime.AddSeconds(1), dealerRate: "3");
        Assert.Equal(205, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sent, await StatusAsync(c, id));
    }

    // ---------------------------------------------------------------- rulings

    [Fact]
    public async Task Min_throughput_across_brand_units_of_the_batch()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(50));
        // Rooftop B is its own brand unit (separate EIN, business profile Done) with a slower campaign.
        await OwnBrandUnitAsync(c.TenantId, c.B);
        await CampaignConfigAsync(c.TenantId, c.B, Throughput(20));
        var audience = (await CustomersAsync(c.TenantId, 30, c.A)).Concat(await CustomersAsync(c.TenantId, 30, c.B)).ToList();
        var id = await CampaignAsync(c, audience);

        await RunJobAsync(c, id, Daytime);
        Assert.Equal(20, (await SendsAsync(c, id)).Count);
        Assert.Equal([Daytime.AddSeconds(60)], await JobsAsync(c, id));

        // Only the group's unit involved (A's customers and customers without a store): the group's 50. A minute later, so the first
        // campaign's 20 (on the group's unit: its rooftop is A) are out of the window (fix round 1: one budget per unit).
        var onlyA = await CampaignAsync(c, (await CustomersAsync(c.TenantId, 30, c.A)).Concat(await CustomersAsync(c.TenantId, 30)));
        await RunJobAsync(c, onlyA, Daytime.AddSeconds(60));
        Assert.Equal(50, (await SendsAsync(c, onlyA)).Count);

        // A rooftop whose business profile is not Done is still on the group's unit: its own campaign row does not count.
        var d = await SetupAsync();
        await CampaignConfigAsync(d.TenantId, null, Throughput(40));
        await OwnBrandUnitAsync(d.TenantId, d.B, OnboardingStepStatus.WaitingOnProvider);
        await CampaignConfigAsync(d.TenantId, d.B, Throughput(5));
        var mixed = await CampaignAsync(d, (await CustomersAsync(d.TenantId, 30, d.A)).Concat(await CustomersAsync(d.TenantId, 30, d.B)));
        await RunJobAsync(d, mixed, Daytime);
        Assert.Equal(40, (await SendsAsync(d, mixed)).Count);
    }

    // ---------------------------------------------------------------- fix round 1 (I1): one budget per brand unit

    /// <summary>Makes <paramref name="rooftopId"/> a live brand unit of its own (every SmsBrand step Done, campaign at <paramref name="perMinute"/>) with a sender.</summary>
    private async Task LiveOwnUnitAsync(Ctx c, Guid rooftopId, int perMinute)
    {
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            foreach (var step in OnboardingSteps.For(OnboardingTrack.SmsBrand))
                db.Add(new MessagingOnboarding
                {
                    TenantId = c.TenantId, Track = OnboardingTrack.SmsBrand, RooftopId = rooftopId, Step = step, Status = OnboardingStepStatus.Done,
                    UpdatedByName = "test", ConfigJson = step == OnboardingSteps.Campaign ? Throughput(perMinute) : null,
                });
            await db.SaveChangesAsync();
        }
        await Routing.AssignInboundAddressAsync(Sql, c.TenantId, rooftopId, "Sms", "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture), "crm");
    }

    [Fact]
    public async Task Concurrent_campaigns_on_one_unit_share_its_budget()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(25));
        var first = await CampaignAsync(c, await CustomersAsync(c.TenantId, 40));
        var second = await CampaignAsync(c, await CustomersAsync(c.TenantId, 40));

        // Both run at once: the unit's lock makes them take turns, and together they attempt the unit's 25, not 50.
        await Task.WhenAll(RunJobAsync(c, first, Daytime), RunJobAsync(c, second, Daytime));
        Assert.Equal(25, (await SendsAsync(c, first)).Count + (await SendsAsync(c, second)).Count);
        Assert.Equal([Daytime.AddSeconds(60)], await JobsAsync(c, first));
        Assert.Equal([Daytime.AddSeconds(60)], await JobsAsync(c, second));

        // Each later minute: the unit's 25 again, shared. Within the same minute, nothing more.
        await Task.WhenAll(RunJobAsync(c, first, Daytime.AddSeconds(30)), RunJobAsync(c, second, Daytime.AddSeconds(30)));
        Assert.Equal(25, (await SendsAsync(c, first)).Count + (await SendsAsync(c, second)).Count);
        await Task.WhenAll(RunJobAsync(c, first, Daytime.AddSeconds(60)), RunJobAsync(c, second, Daytime.AddSeconds(60)));
        Assert.Equal(50, (await SendsAsync(c, first)).Count + (await SendsAsync(c, second)).Count);

        // A rooftop B campaign on the group's unit (B has no own brand) shares it too.
        var atB = await CampaignAsync(c, await CustomersAsync(c.TenantId, 5), rooftopId: c.B);
        await Routing.AssignInboundAddressAsync(Sql, c.TenantId, c.B, "Sms", "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture), "crm");
        await RunJobAsync(c, atB, Daytime.AddSeconds(90));
        Assert.Empty(await SendsAsync(c, atB));
    }

    [Fact]
    public async Task Campaigns_on_different_units_do_not_share_a_budget()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(25));
        await LiveOwnUnitAsync(c, c.B, 15);
        var atA = await CampaignAsync(c, await CustomersAsync(c.TenantId, 40));
        var atB = await CampaignAsync(c, await CustomersAsync(c.TenantId, 40), rooftopId: c.B);

        await Task.WhenAll(RunJobAsync(c, atA, Daytime), RunJobAsync(c, atB, Daytime));

        Assert.Equal(25, (await SendsAsync(c, atA)).Count);
        var sendsB = await SendsAsync(c, atB);
        Assert.Equal(15, sendsB.Count);
        Assert.All(sendsB, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
    }

    [Fact]
    public async Task Zero_budget_reschedules_without_touching_recipients()
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, Throughput(10));
        var first = await CampaignAsync(c, await CustomersAsync(c.TenantId, 10));
        await RunJobAsync(c, first, Daytime);
        Assert.Equal(10, (await SendsAsync(c, first)).Count);

        var audience = await CustomersAsync(c.TenantId, 12);
        var second = await CampaignAsync(c, audience);
        var messagesBefore = await MessageCountAsync(c);
        await RunJobAsync(c, second, Daytime.AddSeconds(20));

        // Nothing written for the second campaign: no sends, no skips, no not-before; still Sending, back when the minute is over.
        Assert.Empty(await SendsAsync(c, second));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var rows = await db.Set<CampaignAudience>().AsNoTracking().Where(a => a.CampaignId == second).ToListAsync();
            Assert.Equal(12, rows.Count);
            Assert.All(rows, a => Assert.Null(a.NotBefore));
        }
        Assert.Equal(messagesBefore, await MessageCountAsync(c));
        Assert.Equal(CampaignStatus.Sending, await StatusAsync(c, second));
        Assert.Equal([Daytime.AddSeconds(80)], await JobsAsync(c, second));

        // A minute after the first campaign's batch, the budget is back.
        await RunJobAsync(c, second, Daytime.AddSeconds(80));
        Assert.Equal(10, (await SendsAsync(c, second)).Count);
        Assert.All(await SendsAsync(c, second), s => Assert.Equal(Daytime.AddSeconds(80), s.AttemptedAt));
    }

    [Theory]
    [InlineData("{\"throughputPerMinute\":\"lots\"}")]
    [InlineData("{\"throughputPerMinute\":100000}")]
    [InlineData("{\"throughputPerMinute\":0}")]
    [InlineData("{\"throughputPerMinute\":-5}")]
    [InlineData("{\"throughputPerMinute\":12.5}")]
    [InlineData("[600]")]
    public async Task Garbage_throughput_falls_back_to_60_with_warning(string configJson)
    {
        var c = await SetupAsync();
        await CampaignConfigAsync(c.TenantId, null, configJson);
        var id = await CampaignAsync(c, await CustomersAsync(c.TenantId, 70));
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, logger: logger);

        Assert.Equal(BrandThroughput.Default, (await SendsAsync(c, id)).Count);
        Guid stepId;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            stepId = await db.Set<MessagingOnboarding>().Where(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == null && o.Step == OnboardingSteps.Campaign)
                .Select(o => o.Id).SingleAsync();
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(stepId.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.Contains(c.TenantId.ToString(), warning.Message, StringComparison.Ordinal);
        // Ids only: never the stored value.
        Assert.DoesNotContain(configJson, warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("lots", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", null, false)]
    [InlineData("{}", null, false)]
    [InlineData("{\"throughputPerMinute\":null}", null, false)]
    [InlineData("{\"throughputPerMinute\":240,\"other\":1}", 240, false)]
    [InlineData("{\"throughputPerMinute\":1}", 1, false)]
    [InlineData("{\"throughputPerMinute\":6000}", 6000, false)]
    [InlineData("{\"throughputPerMinute\":6001}", null, true)]
    [InlineData("{\"throughputPerMinute\":\"240\"}", null, true)]
    [InlineData("{\"throughputPerMinute\":true}", null, true)]
    [InlineData("not json", null, true)]
    [InlineData("\"240\"", null, true)]
    public void Read_parses_only_whole_numbers_in_range(string? json, int? expected, bool invalid)
    {
        Assert.Equal(expected, BrandThroughput.Read(json, out var bad));
        Assert.Equal(invalid, bad);
    }

    [Fact]
    public void Twilio_mps_becomes_per_minute_rounded_down_lowest_carrier()
    {
        static int? Of(string json) => BrandThroughput.PerMinuteFromCampaign(JsonDocument.Parse(json).RootElement);
        Assert.Equal(240, Of("""{"rate_limits":{"att":{"mps":4,"msg_class":"A"},"tmobile":{"brand_tier":"TOP"}}}"""));
        Assert.Equal(270, Of("""{"rate_limits":{"att":{"mps":4.5}}}"""));
        Assert.Equal(12, Of("""{"rate_limits":{"att":{"mps":0.2}}}"""));
        Assert.Equal(1, Of("""{"rate_limits":{"att":{"mps":0.001}}}"""));
        Assert.Equal(60, Of("""{"rate_limits":{"att":{"mps":10},"other":{"mps":1}}}"""));
        Assert.Equal(120, Of("""{"mps":2,"rate_limits":{"att":{"mps":10}}}"""));
        Assert.Equal(BrandThroughput.Max, Of("""{"rate_limits":{"att":{"mps":600}}}"""));
        Assert.Null(Of("""{"rate_limits":{"tmobile":{"brand_tier":"TOP"}}}"""));
        Assert.Null(Of("""{"rate_limits":null}"""));
        Assert.Null(Of("""{"rate_limits":{"att":{"mps":0}}}"""));
        Assert.Null(Of("""{"rate_limits":{"att":{"mps":"lots"}}}"""));
        Assert.Null(Of("""{"campaign_status":"VERIFIED"}"""));

        Assert.Equal("{\"other\":1,\"throughputPerMinute\":30}", BrandThroughput.With("{\"other\":1,\"throughputPerMinute\":5}", 30));
        Assert.Equal("{\"throughputPerMinute\":30}", BrandThroughput.With("[1]", 30));
        Assert.Equal("{\"throughputPerMinute\":30}", BrandThroughput.With(null, 30));
    }

    [Fact]
    public void Options_batch_size_is_validated()
    {
        static Microsoft.Extensions.Configuration.IConfiguration Config(string? size) => new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(size is null ? [] : [new KeyValuePair<string, string?>(CampaignSendOptions.BatchSizeKey, size)]).Build();
        Assert.Equal(CampaignSendOptions.DefaultBatchSize, CampaignSendOptions.From(Config(null)).BatchSize);
        Assert.Equal(50, CampaignSendOptions.From(Config("50")).BatchSize);
        foreach (var bad in new[] { "0", "1001", "-1", "many", "1.5" })
        {
            var e = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(Config(bad)));
            Assert.Contains(CampaignSendOptions.BatchSizeKey, e.Message, StringComparison.Ordinal);
        }
    }
}
