using System.Globalization;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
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
/// User decision Q1: a campaign whose sending gate is closed (any <see cref="SendGateReasons"/> reason) pauses: no
/// <see cref="CampaignSend"/> row is written, it stays <c>Sending</c> and the job rechecks every
/// <see cref="CampaignSendOptions.GateRecheckDelay"/>. When the gate reopens it carries on where it stopped. Only after
/// <see cref="CampaignSendOptions.GateMaxWait"/> of continuous block (<see cref="Campaign.GateBlockedSince"/>) are the remaining recipients
/// skipped with the gate's reason, as before. The allowance block (<c>allowance-exceeded</c>) is unchanged (AllowanceTests).
/// </summary>
[Collection("platform")]
public sealed class CampaignGatePauseTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private const string PostalAddress = "1 Main St, Springfield, IL 62701";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York: inside the 08:00-21:00 window, later than any real clock during a run.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private static readonly TimeSpan Recheck = TimeSpan.FromMinutes(15);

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
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) =>
            Task.FromResult(new ProviderSendResult("s-" + Guid.NewGuid()));
    }

    private sealed class NullEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            Task.FromResult(new ProviderSendResult("e-" + Guid.NewGuid()));
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    // ---------------------------------------------------------------- setup

    private sealed record Ctx(Guid TenantId, Guid A, Guid B, Guid SmsTemplateId, Guid EmailTemplateId);

    /// <summary>A tenant (Eastern) with rooftops A and B, both channels entitled and live, crm senders at A, and one template per channel.</summary>
    private async Task<Ctx> SetupAsync()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "GatePause");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        Guid sms, email;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = Eastern });
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = CampaignSendJobHandler.PostalAddressKey, Value = PostalAddress });
            var smsTemplate = new MessageTemplate { TenantId = tenantId, Name = "Pause SMS", Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}}, specials!" };
            var emailTemplate = new MessageTemplate { TenantId = tenantId, Name = "Pause email", Channel = ContactChannel.Email, Subject = "Specials", Body = "<p>Specials!</p>" };
            db.AddRange(smsTemplate, emailTemplate);
            await db.SaveChangesAsync();
            (sms, email) = (smsTemplate.Id, emailTemplate.Id);
        }

        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture), "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        return new Ctx(tenantId, a, b, sms, email);
    }

    /// <summary><paramref name="count"/> customers with a unique primary email address each (fictional).</summary>
    private async Task<(List<Guid> Ids, List<string> Addresses)> CustomersAsync(Guid tenantId, int count)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var ids = new List<Guid>();
        var addresses = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var customer = new Customer
            {
                TenantId = tenantId, Type = CustomerType.Individual, FirstName = "G" + i.ToString("D2", CultureInfo.InvariantCulture), LastName = "Gate",
                LifecycleStage = LifecycleStage.Customer,
            };
            db.Add(customer);
            var address = $"g{i}-{Guid.NewGuid():N}@customer.example";
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = address, Label = ContactLabel.Home, IsPrimary = true });
            ids.Add(customer.Id);
            addresses.Add(address);
        }

        await db.SaveChangesAsync();
        return (ids, addresses);
    }

    /// <summary>An email campaign already snapshotted (Sending) at rooftop A with <paramref name="audience"/> pending.</summary>
    private async Task<Guid> CampaignAsync(Ctx c, IEnumerable<Guid> audience)
    {
        var campaign = new Campaign
        {
            TenantId = c.TenantId, RooftopId = c.A, Name = "Pause", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
            MessageTemplateId = c.EmailTemplateId, SegmentDefinitionJson = "{\"all\":[]}", AudienceAllRooftops = true,
        };
        await using var db = TenantScope.Create(Sql, c.TenantId);
        db.Add(campaign);
        foreach (var id in audience)
            db.Add(new CampaignAudience { TenantId = c.TenantId, CampaignId = campaign.Id, CustomerId = id });
        await db.SaveChangesAsync();
        return campaign.Id;
    }

    /// <summary>Two recipients per run, so a five-recipient campaign takes three runs.</summary>
    private static readonly CampaignSendOptions Options = new() { BatchSize = 2 };

    /// <summary>
    /// Runs the campaign job as SchedulerHost does (one transaction) at <paramref name="now"/>. With <paramref name="open"/> false the dealer
    /// has switched email off at rooftop A (<c>email.enabled = false</c>): the gate answers <see cref="SendGateReasons.ChannelDisabled"/>.
    /// </summary>
    private async Task RunJobAsync(Ctx c, Guid campaignId, DateTime now, bool open, ILogger<CampaignSendJobHandler>? logger = null)
    {
        var time = new FixedTime(now);
        var tenant = new Dictionary<string, string>(StringComparer.Ordinal) { [RooftopClock.SettingKey] = Eastern, [CampaignSendJobHandler.PostalAddressKey] = PostalAddress };
        var rooftops = new Dictionary<Guid, IReadOnlyDictionary<string, string>>();
        if (!open)
            rooftops[c.A] = new Dictionary<string, string>(StringComparer.Ordinal) { [SettingKeys.EmailEnabled] = "false" };
        var settings = new FakeSettings(tenant, rooftops);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail());
        var handler = new CampaignSendJobHandler(messages, CrmTestData.Resolver(settings, time, new NullSms(), new NullEmail()), CrmTestData.Allowance(settings),
            CrmTestData.Tokens(), settings, time, Options, logger ?? NullLogger<CampaignSendJobHandler>.Instance);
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

    private async Task<Campaign> CampaignRowAsync(Ctx c, Guid campaignId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        return await db.Set<Campaign>().AsNoTracking().SingleAsync(x => x.Id == campaignId);
    }

    private async Task<List<(Guid CustomerId, Guid MessageId)>> MessagesAsync(Ctx c, Guid campaignId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var sent = await db.Set<CampaignSend>().AsNoTracking().Where(s => s.CampaignId == campaignId && s.MessageId != null)
            .Select(s => s.MessageId!.Value).ToListAsync();
        return await (from m in db.Set<Message>().AsNoTracking()
                      join v in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals v.Id
                      where sent.Contains(m.Id)
                      select new { v.CustomerId, m.Id }).Select(x => new ValueTuple<Guid, Guid>(x.CustomerId, x.Id)).ToListAsync();
    }

    private async Task<List<DateTime>> JobsAsync(Ctx c, Guid campaignId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
            ("@t", c.TenantId), ("@k", CrmEvents.CampaignSendJob), ("@r", campaignId)))
        .Select(r => (DateTime)r[0]!).ToList();

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Gate_closed_mid_campaign_pauses_without_writing_rows()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);

        await RunJobAsync(c, id, Daytime, open: true);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);

        // The dealer switches email off between two batches: nothing written, nobody skipped, still Sending, back in 15 minutes.
        var closedAt = Daytime.AddSeconds(1);
        await RunJobAsync(c, id, closedAt, open: false);
        var sends = await SendsAsync(c, id);
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal(closedAt, row.GateBlockedSince);
        Assert.Equal([closedAt + Recheck], await JobsAsync(c, id));

        // Still closed at the recheck: the same, and the block's start is kept (the 24-hour clock is not restarted).
        await RunJobAsync(c, id, closedAt + Recheck, open: false);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal(closedAt, row.GateBlockedSince);
        Assert.Equal([closedAt + Recheck + Recheck], await JobsAsync(c, id));
    }

    [Fact]
    public async Task Gate_reopened_resumes_and_each_recipient_gets_one_message()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);

        await RunJobAsync(c, id, Daytime, open: true);
        await RunJobAsync(c, id, Daytime.AddSeconds(1), open: false);
        await RunJobAsync(c, id, Daytime.AddSeconds(1) + Recheck, open: false);

        // Open again: the next batch (normal size) goes, the block is cleared and the normal cadence is back.
        var reopened = Daytime.AddHours(2);
        await RunJobAsync(c, id, reopened, open: true);
        Assert.Equal(4, (await SendsAsync(c, id)).Count);
        var row = await CampaignRowAsync(c, id);
        Assert.Null(row.GateBlockedSince);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal([reopened + CampaignSendJobHandler.NextBatchDelay], await JobsAsync(c, id));

        await RunJobAsync(c, id, reopened.AddSeconds(1), open: true);
        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(audience.Order(), sends.Select(s => s.CustomerId).Order());
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);

        // Exactly one message per recipient.
        var messages = await MessagesAsync(c, id);
        Assert.Equal(5, messages.Count);
        Assert.Equal(audience.Order(), messages.Select(m => m.CustomerId).Order());
    }

    [Fact]
    public async Task Gate_closed_for_24_hours_skips_the_rest_with_the_gate_reason()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);

        await RunJobAsync(c, id, Daytime, open: true);
        var closedAt = Daytime.AddSeconds(1);
        await RunJobAsync(c, id, closedAt, open: false);

        // A minute short of 24 hours: still paused.
        await RunJobAsync(c, id, closedAt.AddHours(24).AddMinutes(-1), open: false);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sending, (await CampaignRowAsync(c, id)).Status);

        // 24 hours of continuous block: back to the old behaviour, batch by batch, until the campaign ends Sent.
        var expired = closedAt.AddHours(24);
        await RunJobAsync(c, id, expired, open: false);
        Assert.Equal(4, (await SendsAsync(c, id)).Count);
        Assert.Equal([expired + CampaignSendJobHandler.NextBatchDelay], await JobsAsync(c, id));
        await RunJobAsync(c, id, expired.AddSeconds(1), open: false);

        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        var skipped = sends.Where(s => s.Status != CampaignSendStatus.Sent).ToList();
        Assert.Equal(3, skipped.Count);
        Assert.All(skipped, s =>
        {
            Assert.Equal(CampaignSendStatus.Skipped, s.Status);
            Assert.Equal(SendGateReasons.ChannelDisabled, s.Error);
            Assert.Null(s.MessageId);
        });
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        Assert.Equal(2, (await MessagesAsync(c, id)).Count);
    }

    [Fact]
    public async Task Block_that_clears_and_recurs_restarts_the_24_hour_clock()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);

        // Blocked from the first run.
        await RunJobAsync(c, id, Daytime, open: false);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Equal(Daytime, (await CampaignRowAsync(c, id)).GateBlockedSince);

        // Open 8 hours later (all times inside the 08:00-21:00 window, so quiet hours defer nobody): a batch goes and the block is cleared.
        await RunJobAsync(c, id, Daytime.AddHours(8), open: true);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Null((await CampaignRowAsync(c, id)).GateBlockedSince);

        // Closed again: a new block starts. 30 hours after the first block (21 after this one) it is still a pause, not a skip.
        var again = Daytime.AddHours(9);
        await RunJobAsync(c, id, again, open: false);
        await RunJobAsync(c, id, Daytime.AddHours(30), open: false);
        var sends = await SendsAsync(c, id);
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(again, row.GateBlockedSince);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal([Daytime.AddHours(30) + Recheck], await JobsAsync(c, id));

        // 24 hours after the second block began, the rest is skipped.
        await RunJobAsync(c, id, again.AddHours(24), open: false);
        Assert.Equal(4, (await SendsAsync(c, id)).Count);
    }

    [Fact]
    public async Task Paused_campaign_can_be_cancelled()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        await RunJobAsync(c, id, Daytime, open: true);
        await RunJobAsync(c, id, Daytime.AddSeconds(1), open: false);
        Assert.Single(await JobsAsync(c, id));

        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var row = await db.Set<Campaign>().AsNoTracking().SingleAsync(x => x.Id == id);
            var settings = new FakeSettings(new Dictionary<string, string>(), new Dictionary<Guid, IReadOnlyDictionary<string, string>>());
            var service = new CampaignService(db, new SqlJobScheduler(db), settings, CrmTestData.Tokens(), new FixedTime(Daytime.AddMinutes(5)),
                NullLogger<CampaignService>.Instance);
            var result = await service.CancelAsync(id, row.RowVersion, new HashSet<Guid> { c.A }, Ct);
            Assert.Equal(CampaignOutcome.Ok, result.Outcome);
        }

        Assert.Empty(await JobsAsync(c, id));
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignRowAsync(c, id)).Status);

        // A run already claimed (or the gate reopening) changes nothing: the guard stops it.
        await RunJobAsync(c, id, Daytime.AddSeconds(1) + Recheck, open: true);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignRowAsync(c, id)).Status);
        Assert.Empty(await JobsAsync(c, id));
    }

    [Fact]
    public async Task Pause_and_resume_are_logged_once_with_ids_only()
    {
        var c = await SetupAsync();
        var (audience, addresses) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, open: true, logger);
        await RunJobAsync(c, id, Daytime.AddSeconds(1), open: false, logger);
        await RunJobAsync(c, id, Daytime.AddSeconds(1) + Recheck, open: false, logger);
        await RunJobAsync(c, id, Daytime.AddHours(1), open: true, logger);
        await RunJobAsync(c, id, Daytime.AddHours(1).AddSeconds(1), open: true, logger);

        var paused = Assert.Single(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, paused.Level);
        Assert.Contains(id.ToString(), paused.Message, StringComparison.Ordinal);
        Assert.Contains(SendGateReasons.ChannelDisabled, paused.Message, StringComparison.Ordinal);
        var resumed = Assert.Single(logger.Entries, e => e.Message.Contains("resumed", StringComparison.Ordinal));
        Assert.Contains(id.ToString(), resumed.Message, StringComparison.Ordinal);
        Assert.All(logger.Entries, e => Assert.All(addresses, a => Assert.DoesNotContain(a, e.Message, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
    }

    [Fact]
    public void Options_gate_settings_are_validated()
    {
        static IConfiguration Config(string key, string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>(key, value)]).Build();

        Assert.Equal(TimeSpan.FromMinutes(15), CampaignSendOptions.From(Config(CampaignSendOptions.GateRecheckDelayKey, null)).GateRecheckDelay);
        Assert.Equal(TimeSpan.FromHours(24), CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, null)).GateMaxWait);
        Assert.Equal(TimeSpan.FromMinutes(5), CampaignSendOptions.From(Config(CampaignSendOptions.GateRecheckDelayKey, "00:05:00")).GateRecheckDelay);
        Assert.Equal(TimeSpan.FromDays(2), CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, "2.00:00:00")).GateMaxWait);
        Assert.Equal(TimeSpan.FromMinutes(1), CampaignSendOptions.From(Config(CampaignSendOptions.GateRecheckDelayKey, "00:01:00")).GateRecheckDelay);
        Assert.Equal(TimeSpan.FromHours(6), CampaignSendOptions.From(Config(CampaignSendOptions.GateRecheckDelayKey, "06:00:00")).GateRecheckDelay);
        Assert.Equal(TimeSpan.FromHours(1), CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, "01:00:00")).GateMaxWait);
        Assert.Equal(TimeSpan.FromDays(7), CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, "7.00:00:00")).GateMaxWait);

        foreach (var bad in new[] { "00:00:59", "06:00:01", "-00:15:00", "soon" })
        {
            var e = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(Config(CampaignSendOptions.GateRecheckDelayKey, bad)));
            Assert.Contains(CampaignSendOptions.GateRecheckDelayKey, e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(bad, e.Message, StringComparison.Ordinal);
        }

        foreach (var bad in new[] { "00:59:59", "7.00:00:01", "-1.00:00:00", "forever" })
        {
            var e = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, bad)));
            Assert.Contains(CampaignSendOptions.GateMaxWaitKey, e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(bad, e.Message, StringComparison.Ordinal);
        }
    }
}
