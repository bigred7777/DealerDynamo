using System.Globalization;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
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
    private async Task<Guid> CampaignAsync(Ctx c, IEnumerable<Guid> audience, bool sms = false)
    {
        var campaign = new Campaign
        {
            TenantId = c.TenantId, RooftopId = c.A, Name = "Pause", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
            MessageTemplateId = sms ? c.SmsTemplateId : c.EmailTemplateId, SegmentDefinitionJson = "{\"all\":[]}", AudienceAllRooftops = true,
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
    private async Task RunJobAsync(
        Ctx c, Guid campaignId, DateTime now, bool open, ILogger<CampaignSendJobHandler>? logger = null, CampaignSendOptions? options = null)
    {
        var time = new FixedTime(now);
        var settings = Settings(c, open);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail());
        var handler = new CampaignSendJobHandler(messages, CrmTestData.Resolver(settings, time, new NullSms(), new NullEmail()), CrmTestData.Allowance(settings),
            CrmTestData.Tokens(), settings, time, options ?? Options, logger ?? NullLogger<CampaignSendJobHandler>.Instance);
        await using var db = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        await tx.CommitAsync(Ct);
    }

    /// <summary>The tenant's settings; with <paramref name="open"/> false the dealer has switched both channels off at rooftop A.</summary>
    private static FakeSettings Settings(Ctx c, bool open)
    {
        var tenant = new Dictionary<string, string>(StringComparer.Ordinal) { [RooftopClock.SettingKey] = Eastern, [CampaignSendJobHandler.PostalAddressKey] = PostalAddress };
        var rooftops = new Dictionary<Guid, IReadOnlyDictionary<string, string>>();
        if (!open)
            rooftops[c.A] = new Dictionary<string, string>(StringComparer.Ordinal) { [SettingKeys.EmailEnabled] = "false", [SettingKeys.SmsEnabled] = "false" };
        return new FakeSettings(tenant, rooftops);
    }

    /// <summary>Dispatches every Queued outbound message of the tenant as the Workers would (claim, provider, outcome) at <paramref name="now"/>.</summary>
    private async Task<List<SendOutcome>> DispatchAsync(Ctx c, DateTime now, bool open)
    {
        var settings = Settings(c, open);
        var sender = CrmTestData.Sender(settings, new FixedTime(now), new NullSms(), new NullEmail());
        List<Guid> queued;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            queued = await db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Outbound && m.DeliveryStatus == DeliveryStatus.Queued)
                .Select(m => m.Id).ToListAsync();
        var outcomes = new List<SendOutcome>();
        foreach (var id in queued)
        {
            await using var db = TenantScope.Create(Sql, c.TenantId);
            outcomes.Add(await sender.SendAsync(db, id, Ct));
        }

        return outcomes;
    }

    /// <summary>A campaign's rows, soft-deleted (released) ones included.</summary>
    private async Task<List<CampaignSend>> AllSendsAsync(Ctx c, Guid campaignId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        return await db.Set<CampaignSend>().IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == c.TenantId && s.CampaignId == campaignId).ToListAsync();
    }

    /// <summary><paramref name="count"/> customers with a unique fictional mobile and a written SMS opt-in each.</summary>
    private async Task<List<Guid>> SmsCustomersAsync(Guid tenantId, int count)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var first = Random.Shared.Next(2_000_000, 9_000_000);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var customer = new Customer
            {
                TenantId = tenantId, Type = CustomerType.Individual, FirstName = "S" + i.ToString("D3", CultureInfo.InvariantCulture), LastName = "Gate",
                LifecycleStage = LifecycleStage.Customer,
            };
            db.Add(customer);
            var phone = "+1555" + (first + i).ToString(CultureInfo.InvariantCulture);
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = phone, Label = ContactLabel.Mobile, IsPrimary = true });
            db.Add(new ContactConsent
            {
                TenantId = tenantId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn, Source = "test",
                Basis = ConsentBasis.Written, EvidenceRef = "form:test", CapturedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            ids.Add(customer.Id);
        }

        await db.SaveChangesAsync();
        return ids;
    }

    /// <summary>The group brand unit's throughput per minute (its <c>SmsBrand/campaign</c> ConfigJson).</summary>
    private async Task ThroughputAsync(Guid tenantId, int perMinute)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var row = await db.Set<MessagingOnboarding>().SingleAsync(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == null && o.Step == OnboardingSteps.Campaign);
        row.ConfigJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { [BrandThroughput.ConfigMember] = perMinute });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Holds the group brand unit's SMS pacing lock (<c>sms-pace:{tenant}:group</c>) on its own connection until disposed, so a run that asks
    /// for it waits <see cref="CampaignSendJobHandler.PacingLockTimeout"/> and logs that the lock was busy.
    /// </summary>
    private async Task<IAsyncDisposable> HoldPacingLockAsync(Guid tenantId)
    {
        var connection = new Microsoft.Data.SqlClient.SqlConnection(Sql.AdminConnectionString);
        await connection.OpenAsync();
        var tx = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r";
            command.Parameters.AddWithValue("@resource", $"sms-pace:{tenantId:N}:group");
            Assert.True((int)(await command.ExecuteScalarAsync())! >= 0);
        }

        return new Held(connection, tx);
    }

    private sealed class Held(Microsoft.Data.SqlClient.SqlConnection connection, Microsoft.Data.SqlClient.SqlTransaction tx) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await tx.RollbackAsync();
            await connection.DisposeAsync();
        }
    }

    private static bool LockBusy(ListLogger<CampaignSendJobHandler> logger) =>
        logger.Entries.Any(e => e.Message.Contains("pacing lock was busy", StringComparison.Ordinal));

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

        // 24 hours of continuous block (fix round 1, I2): every remaining recipient skipped in this one run, not an attempt (AttemptedAt
        // null), and the campaign ends Sent with the block cleared (M4).
        var expired = closedAt.AddHours(24);
        await RunJobAsync(c, id, expired, open: false);

        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        var skipped = sends.Where(s => s.Status != CampaignSendStatus.Sent).ToList();
        Assert.Equal(3, skipped.Count);
        Assert.All(skipped, s =>
        {
            Assert.Equal(CampaignSendStatus.Skipped, s.Status);
            Assert.Equal(SendGateReasons.ChannelDisabled, s.Error);
            Assert.Null(s.MessageId);
            Assert.Null(s.AttemptedAt);
        });
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sent, row.Status);
        Assert.Null(row.GateBlockedSince);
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

        // 24 hours after the second block began, the rest is skipped (in one run).
        await RunJobAsync(c, id, again.AddHours(24), open: false);
        Assert.Equal(5, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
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
        var cancelled = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.GateBlockedSince);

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

        // M6: the recheck must be shorter than the maximum wait.
        var both = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CampaignSendOptions.GateRecheckDelayKey] = "03:00:00", [CampaignSendOptions.GateMaxWaitKey] = "02:00:00",
        }).Build();
        var tooLong = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(both));
        Assert.Contains(CampaignSendOptions.GateRecheckDelayKey, tooLong.Message, StringComparison.Ordinal);
        Assert.Contains(CampaignSendOptions.GateMaxWaitKey, tooLong.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => new CampaignSendOptions { GateRecheckDelay = TimeSpan.FromHours(1), GateMaxWait = TimeSpan.FromHours(1) }.Validate());
        new CampaignSendOptions { GateRecheckDelay = TimeSpan.FromMinutes(59), GateMaxWait = TimeSpan.FromHours(1) }.Validate();

        foreach (var bad in new[] { "00:59:59", "7.00:00:01", "-1.00:00:00", "forever" })
        {
            var e = Assert.Throws<InvalidOperationException>(() => CampaignSendOptions.From(Config(CampaignSendOptions.GateMaxWaitKey, bad)));
            Assert.Contains(CampaignSendOptions.GateMaxWaitKey, e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(bad, e.Message, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- fix round 1

    [Fact]
    public async Task Messages_failed_by_the_gate_at_claim_release_their_recipients_who_are_sent_once_when_it_reopens()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 2);
        var id = await CampaignAsync(c, audience);

        // One run queues both (BatchSize 2) and the campaign finishes: every recipient has a Sent row.
        await RunJobAsync(c, id, Daytime, open: true);
        Assert.Equal(2, (await SendsAsync(c, id)).Count(s => s.Status == CampaignSendStatus.Sent));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        var firstMessages = (await MessagesAsync(c, id)).Select(m => m.MessageId).ToList();

        // The dealer switches email off before the Workers dispatch: the claim fails both on the gate reason (no provider call), gives the
        // recipients back (their rows soft-deleted, so they are pending again) and reopens the campaign, its job due now.
        var dispatchAt = Daytime.AddSeconds(30);
        Assert.All(await DispatchAsync(c, dispatchAt, open: false), o => Assert.Equal(SendOutcome.Failed, o));
        Assert.Empty(await SendsAsync(c, id));
        var released = await AllSendsAsync(c, id);
        Assert.Equal(2, released.Count);
        Assert.All(released, s => Assert.True(s.IsDeleted));
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal([dispatchAt], await JobsAsync(c, id));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var failed = await db.Set<Message>().AsNoTracking().Where(m => firstMessages.Contains(m.Id)).ToListAsync();
            Assert.All(failed, m => Assert.Equal(DeliveryStatus.Failed, m.DeliveryStatus));
            var notes = await db.Set<Activity>().AsNoTracking()
                .Where(a => a.CustomerId != null && audience.Contains(a.CustomerId.Value) && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body!).ToListAsync();
            Assert.Equal(2, notes.Count);
            Assert.All(notes, n => Assert.Contains("will send to this customer again when sending reopens", n, StringComparison.Ordinal));
        }

        // Its job runs while the gate is still closed: the campaign pauses.
        await RunJobAsync(c, id, dispatchAt, open: false);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Equal(dispatchAt, (await CampaignRowAsync(c, id)).GateBlockedSince);
        Assert.Equal([dispatchAt + Recheck], await JobsAsync(c, id));

        // Reopened: each recipient gets exactly one new message, which is sent.
        var reopened = Daytime.AddHours(1);
        await RunJobAsync(c, id, reopened, open: true);
        var sends = await SendsAsync(c, id);
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(audience.Order(), sends.Select(s => s.CustomerId).Order());
        Assert.DoesNotContain(sends, s => firstMessages.Contains(s.MessageId!.Value));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        Assert.All(await DispatchAsync(c, reopened.AddSeconds(5), open: true), o => Assert.Equal(SendOutcome.Sent, o));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var perCustomer = await (from m in db.Set<Message>().AsNoTracking()
                                     join v in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals v.Id
                                     where m.Direction == Direction.Outbound
                                     group m by v.CustomerId into g
                                     select new { CustomerId = g.Key, Sent = g.Count(m => m.DeliveryStatus == DeliveryStatus.Sent), Total = g.Count() }).ToListAsync();
            Assert.Equal(2, perCustomer.Count);
            Assert.All(perCustomer, x => Assert.Equal((1, 2), (x.Sent, x.Total)));
        }
    }

    [Fact]
    public async Task Gate_failure_at_claim_for_a_cancelled_campaign_records_failed_and_does_not_reopen()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 2);
        var id = await CampaignAsync(c, audience);
        await RunJobAsync(c, id, Daytime, open: true);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var campaign = await db.Set<Campaign>().SingleAsync(x => x.Id == id);
            campaign.Status = CampaignStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        Assert.All(await DispatchAsync(c, Daytime.AddSeconds(30), open: false), o => Assert.Equal(SendOutcome.Failed, o));
        var sends = await SendsAsync(c, id);
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal((CampaignSendStatus.Failed, SendGateReasons.ChannelDisabled), (s.Status, s.Error)));
        Assert.Equal(CampaignStatus.Cancelled, (await CampaignRowAsync(c, id)).Status);
    }

    [Fact]
    public async Task Allowance_failure_at_claim_does_not_release_the_recipient()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 1);
        var id = await CampaignAsync(c, audience);
        await RunJobAsync(c, id, Daytime, open: true);
        // Allowance of 1 already used: the claim fails the message on allowance-exceeded, a final outcome.
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using (var ops = TenantScope.Create(Sql, c.TenantId, connectionString: Sql.PlatformConnectionString))
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.GrantAsync(ops, c.TenantId, null, EntitlementKeys.EmailMonthlyAllowance, "1",
                CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", Ct));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await CrmTestData.Usage(Settings(c, true)).AddAsync(db, c.TenantId, c.A, ProviderChannel.Email, 1, Daytime, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal([SendOutcome.Failed], await DispatchAsync(c, Daytime.AddSeconds(30), open: true));
        var send = Assert.Single(await SendsAsync(c, id));
        Assert.Equal(CampaignSendStatus.Sent, send.Status);
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
    }

    [Fact]
    public async Task Sms_fallback_takes_no_pacing_lock_writes_no_attempt_and_finishes_in_one_run()
    {
        var c = await SetupAsync();
        await ThroughputAsync(c.TenantId, 10);
        var id = await CampaignAsync(c, await SmsCustomersAsync(c.TenantId, 25), sms: true);

        // Blocked from the first run (an SMS pause: no lock, no rows), then 24 hours later still blocked.
        var logger = new ListLogger<CampaignSendJobHandler>();
        await using (await HoldPacingLockAsync(c.TenantId))
        {
            await RunJobAsync(c, id, Daytime, open: false, logger);
            Assert.Empty(await AllSendsAsync(c, id));
            Assert.Equal(Daytime, (await CampaignRowAsync(c, id)).GateBlockedSince);
            Assert.Equal([Daytime + Recheck], await JobsAsync(c, id));

            await RunJobAsync(c, id, Daytime.AddHours(24), open: false, logger);
        }

        Assert.False(LockBusy(logger));
        var sends = await SendsAsync(c, id);
        Assert.Equal(25, sends.Count);
        Assert.All(sends, s =>
        {
            Assert.Equal((CampaignSendStatus.Skipped, SendGateReasons.ChannelDisabled), (s.Status, s.Error));
            Assert.Null(s.AttemptedAt);
        });
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sent, row.Status);
        Assert.Null(row.GateBlockedSince);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("past the maximum wait", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Large_fallback_is_chunked_and_logged_once()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, CampaignSendJobHandler.FallbackChunkSize + 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();
        await RunJobAsync(c, id, Daytime, open: false, logger);
        // A one-tick budget: one chunk per run, so the fallback takes two runs; still one Warning.
        var tight = new CampaignSendOptions { BatchSize = 2, BatchTimeBudget = TimeSpan.FromTicks(1) };
        var expired = Daytime.AddHours(24);
        await RunJobAsync(c, id, expired, open: false, logger, tight);
        Assert.Equal(CampaignSendJobHandler.FallbackChunkSize, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sending, (await CampaignRowAsync(c, id)).Status);
        Assert.Equal([expired + CampaignSendJobHandler.NextBatchDelay], await JobsAsync(c, id));

        await RunJobAsync(c, id, expired.AddSeconds(1), open: false, logger, tight);
        Assert.Equal(audience.Count, (await SendsAsync(c, id)).Count);
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("past the maximum wait", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sms_resume_is_paced_and_a_zero_budget_run_leaves_the_gate_state_alone()
    {
        var c = await SetupAsync();
        var paced = new CampaignSendOptions();
        await ThroughputAsync(c.TenantId, 10);
        var id = await CampaignAsync(c, await SmsCustomersAsync(c.TenantId, 25), sms: true);

        await RunJobAsync(c, id, Daytime, open: false, options: paced);
        Assert.Equal(Daytime, (await CampaignRowAsync(c, id)).GateBlockedSince);

        // Reopened: the resume is paced to the unit's 10 per minute, and the block is cleared.
        var reopened = Daytime.AddHours(1);
        await RunJobAsync(c, id, reopened, open: true, options: paced);
        var sends = await SendsAsync(c, id);
        Assert.Equal(10, sends.Count);
        Assert.All(sends, s => Assert.Equal(reopened, s.AttemptedAt));
        Assert.Null((await CampaignRowAsync(c, id)).GateBlockedSince);
        Assert.Equal([reopened + CampaignSendOptions.SmsNextBatchDelay], await JobsAsync(c, id));

        // A run 20 s later has no budget left: nothing written, and the gate state is untouched (pacing is not a gate block).
        await RunJobAsync(c, id, reopened.AddSeconds(20), open: true, options: paced);
        Assert.Equal(10, (await SendsAsync(c, id)).Count);
        var row = await CampaignRowAsync(c, id);
        Assert.Null(row.GateBlockedSince);
        Assert.Equal(CampaignStatus.Sending, row.Status);

        // A minute after the resume, the next 10.
        await RunJobAsync(c, id, reopened.AddSeconds(60), open: true, options: paced);
        Assert.Equal(20, (await SendsAsync(c, id)).Count);
    }

    [Fact]
    public async Task First_run_of_a_scheduled_campaign_while_blocked_snapshots_and_pauses()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 3);
        Guid id;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var campaign = new Campaign
            {
                TenantId = c.TenantId, RooftopId = c.A, Name = "Scheduled", Type = CampaignType.EquityMining, Status = CampaignStatus.Scheduled,
                ScheduledAt = Daytime.AddMinutes(-1), MessageTemplateId = c.EmailTemplateId,
                SegmentDefinitionJson = "{\"all\":[{\"field\":\"lifecycleStage\",\"op\":\"eq\",\"value\":\"Customer\"}]}", AudienceAllRooftops = true,
            };
            db.Add(campaign);
            await db.SaveChangesAsync();
            id = campaign.Id;
        }

        await RunJobAsync(c, id, Daytime, open: false);
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal(Daytime, row.GateBlockedSince);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Equal([Daytime + Recheck], await JobsAsync(c, id));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(audience.Order(), (await db.Set<CampaignAudience>().AsNoTracking().Where(a => a.CampaignId == id).Select(a => a.CustomerId).ToListAsync()).Order());
    }

    [Fact]
    public async Task Gate_reopened_after_the_maximum_wait_sends_normally()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 3);
        var id = await CampaignAsync(c, audience);
        await RunJobAsync(c, id, Daytime, open: false);

        // 25 hours later the gate is open again before any run has skipped anyone: a normal batch, the block cleared.
        var later = Daytime.AddHours(25);
        await RunJobAsync(c, id, later, open: true);
        var sends = await SendsAsync(c, id);
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Null((await CampaignRowAsync(c, id)).GateBlockedSince);
        await RunJobAsync(c, id, later.AddSeconds(1), open: true);
        Assert.All(await SendsAsync(c, id), s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
    }

    // ---------------------------------------------------------------- Plan 5 Task 3: tenant status

    /// <summary>Plan 5 Task 3: a Suspended dealer's campaign pauses on tenant-inactive (no rows written) and resumes once it is reactivated.</summary>
    [Fact]
    public async Task Campaign_pauses_while_suspended_and_resumes_on_reactivation()
    {
        var c = await SetupAsync();
        var (audience, addresses) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, open: true, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);

        // Suspended between two batches (the dealer's own switches are still on): nothing written, still Sending, back in 15 minutes.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);
        var suspendedAt = Daytime.AddSeconds(1);
        await RunJobAsync(c, id, suspendedAt, open: true, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal(suspendedAt, row.GateBlockedSince);
        Assert.Equal([suspendedAt + Recheck], await JobsAsync(c, id));
        var paused = Assert.Single(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal));
        Assert.Contains(SendGateReasons.TenantInactive, paused.Message, StringComparison.Ordinal);

        // Still suspended at the recheck: no rows.
        await RunJobAsync(c, id, suspendedAt + Recheck, open: true, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Equal(suspendedAt, (await CampaignRowAsync(c, id)).GateBlockedSince);

        // Reactivated: the recheck run sends the next batch and clears the block; the one after finishes the campaign.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        var reactivated = suspendedAt + Recheck + Recheck;
        await RunJobAsync(c, id, reactivated, open: true, logger);
        Assert.Equal(4, (await SendsAsync(c, id)).Count);
        Assert.Null((await CampaignRowAsync(c, id)).GateBlockedSince);
        await RunJobAsync(c, id, reactivated.AddSeconds(1), open: true, logger);
        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        Assert.Equal(5, (await MessagesAsync(c, id)).Count);
        Assert.All(logger.Entries, e => Assert.All(addresses, a => Assert.DoesNotContain(a, e.Message, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Final review C1: a campaign paused by a suspension; meanwhile one recipient texts STOP (honoured while Suspended). On reactivation that
    /// recipient is skipped (no message) and the rest are sent.
    /// </summary>
    [Fact]
    public async Task Stop_during_a_suspension_pause_skips_that_recipient_on_resume()
    {
        var c = await SetupAsync();
        await ThroughputAsync(c.TenantId, 100);
        var paced = new CampaignSendOptions();
        var audience = await SmsCustomersAsync(c.TenantId, 4);
        var id = await CampaignAsync(c, audience, sms: true);
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);

        await RunJobAsync(c, id, Daytime, open: true, options: paced);
        Assert.Empty(await SendsAsync(c, id));
        Assert.Equal(Daytime, (await CampaignRowAsync(c, id)).GateBlockedSince);

        // The second recipient texts STOP while the dealer is Suspended.
        var stopper = audience[1];
        string phone;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            phone = await db.Set<CustomerPhone>().Where(p => p.CustomerId == stopper).Select(p => p.Number).SingleAsync();
        var time = new FixedTime(Daytime.AddMinutes(5));
        var settings = Settings(c, open: true);
        var customers = new DealerPlatform.Crm.Contacts.CustomerService(time);
        var enrollments = new DealerPlatform.Crm.Processes.EnrollmentService(time, NullLogger<DealerPlatform.Crm.Processes.EnrollmentService>.Instance);
        var enrollmentStopper = new DealerPlatform.Crm.Processes.ProcessEnrollmentStopper(enrollments);
        var revocations = new RevocationService(customers, settings, enrollmentStopper, time, NullLogger<RevocationService>.Instance);
        var processor = new DealerPlatform.Crm.Intake.LeadProcessor(customers, new DealerPlatform.Crm.Intake.LeadRouter(), enrollments, settings, time,
            NullLogger<DealerPlatform.Crm.Intake.LeadProcessor>.Instance);
        var inbound = new InboundMessageService(customers, new DealerPlatform.Crm.Intake.LeadIntake(time), processor, revocations, enrollmentStopper, time,
            NullLogger<InboundMessageService>.Instance);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(InboundOutcome.OptedOut,
                (await inbound.HandleSmsAsync(db, c.A, new InboundSms(phone, "+15550000001", "STOP", "SM" + Guid.NewGuid().ToString("N")), Ct)).Outcome);

        // Reactivated: the resume skips the opted-out recipient and sends the rest.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        await RunJobAsync(c, id, Daytime + Recheck, open: true, options: paced);
        var sends = await SendsAsync(c, id);
        Assert.Equal(4, sends.Count);
        var skipped = Assert.Single(sends, s => s.CustomerId == stopper);
        Assert.Equal((CampaignSendStatus.Skipped, (Guid?)null), (skipped.Status, skipped.MessageId));
        Assert.All(sends.Where(s => s.CustomerId != stopper), s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(audience.Where(x => x != stopper).Order(), (await MessagesAsync(c, id)).Select(m => m.CustomerId).Order());
    }

    /// <summary>Plan 5 Task 3 fix round 1: while the dealer is Suspended the pause has no time limit (GateMaxWait does not apply).</summary>
    [Fact]
    public async Task Campaign_stays_paused_past_24_hours_while_suspended_then_resumes()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, open: true, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);

        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);
        var suspendedAt = Daytime.AddSeconds(1);
        // Rechecks across the 24-hour mark and on to 72 hours: nothing written for anyone, still Sending, the block's start kept.
        foreach (var at in new[]
                 {
                     suspendedAt, suspendedAt.AddHours(12), suspendedAt.AddHours(24).AddMinutes(-1), suspendedAt.AddHours(24), suspendedAt.AddHours(30),
                     suspendedAt.AddHours(48), suspendedAt.AddHours(72).AddMinutes(-1),
                 })
        {
            await RunJobAsync(c, id, at, open: true, logger);
            var sends = await AllSendsAsync(c, id);
            Assert.Equal(2, sends.Count);
            Assert.All(sends, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
            var row = await CampaignRowAsync(c, id);
            Assert.Equal(CampaignStatus.Sending, row.Status);
            Assert.Equal(suspendedAt, row.GateBlockedSince);
            Assert.Equal([at + Recheck], await JobsAsync(c, id));
        }

        // The pause is logged once (not per recheck), and nothing was skipped.
        var paused = Assert.Single(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal));
        Assert.Contains(SendGateReasons.TenantInactive, paused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("remaining recipients are skipped", StringComparison.Ordinal));

        // Reactivated 72 hours later: the next run sends and the block is cleared; the campaign completes with every recipient sent.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        var reactivated = suspendedAt.AddHours(72);
        await RunJobAsync(c, id, reactivated, open: true, logger);
        Assert.Equal(4, (await SendsAsync(c, id)).Count);
        var resumed = await CampaignRowAsync(c, id);
        Assert.Null(resumed.GateBlockedSince);
        Assert.Null(resumed.GateBlockedReason);
        await RunJobAsync(c, id, reactivated.AddSeconds(1), open: true, logger);
        var all = await SendsAsync(c, id);
        Assert.Equal(5, all.Count);
        Assert.All(all, s => Assert.Equal(CampaignSendStatus.Sent, s.Status));
        Assert.Equal(audience.Order(), all.Select(s => s.CustomerId).Order());
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
        Assert.Equal(5, (await MessagesAsync(c, id)).Count);
    }

    /// <summary>Plan 5 Task 3 fix round 1: closing is final, so a Closed dealer's remaining recipients are skipped at once (no 24-hour wait).</summary>
    [Fact]
    public async Task Closed_tenant_skips_remaining_recipients_at_once()
    {
        var c = await SetupAsync();
        var (audience, addresses) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, open: true, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);

        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Closed);
        await RunJobAsync(c, id, Daytime.AddSeconds(1), open: true, logger);

        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        var skipped = sends.Where(s => s.Status != CampaignSendStatus.Sent).ToList();
        Assert.Equal(3, skipped.Count);
        Assert.All(skipped, s =>
        {
            Assert.Equal(CampaignSendStatus.Skipped, s.Status);
            Assert.Equal(SendGateReasons.TenantInactive, s.Error);
            Assert.Null(s.MessageId);
            Assert.Null(s.AttemptedAt);
        });
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sent, row.Status);
        Assert.Null(row.GateBlockedSince);
        Assert.Null(row.GateBlockedReason);
        // Nothing new is scheduled (the one job left is the first run's own, due at this run's time, which the scheduler host completes).
        Assert.All(await JobsAsync(c, id), due => Assert.True(due <= Daytime.AddSeconds(1)));
        // No message queued for the skipped recipients (so no provider call), only the first batch's two.
        Assert.Equal(2, (await MessagesAsync(c, id)).Count);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(2, await db.Set<Message>().AsNoTracking().CountAsync(m => m.Direction == Direction.Outbound));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal));
        var closed = Assert.Single(logger.Entries, e => e.Message.Contains("Closed", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, closed.Level);
        Assert.Contains(id.ToString(), closed.Message, StringComparison.Ordinal);
        Assert.All(logger.Entries, e => Assert.All(addresses, a => Assert.DoesNotContain(a, e.Message, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Plan 5 Task 3 fix round 1: a campaign that comes out of a long tenant-inactive pause into another block gets a fresh 24 hours for it
    /// (it pauses, it does not skip at once), and that block's cutoff then applies as usual.
    /// </summary>
    [Fact]
    public async Task Other_block_after_reactivation_gets_a_fresh_24_hours()
    {
        var c = await SetupAsync();
        var (audience, _) = await CustomersAsync(c.TenantId, 5);
        var id = await CampaignAsync(c, audience);
        var logger = new ListLogger<CampaignSendJobHandler>();

        await RunJobAsync(c, id, Daytime, open: true, logger);
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);
        var suspendedAt = Daytime.AddSeconds(1);
        await RunJobAsync(c, id, suspendedAt, open: true, logger);
        await RunJobAsync(c, id, suspendedAt.AddHours(30), open: true, logger);
        var suspendedRow = await CampaignRowAsync(c, id);
        Assert.Equal((suspendedAt, SendGateReasons.TenantInactive), (suspendedRow.GateBlockedSince, suspendedRow.GateBlockedReason));

        // Reactivated after 30 hours, but the dealer has switched email off meanwhile: a new pause on channel-disabled, its clock from now.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        var otherAt = suspendedAt.AddHours(30) + Recheck;
        await RunJobAsync(c, id, otherAt, open: false, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        var row = await CampaignRowAsync(c, id);
        Assert.Equal(CampaignStatus.Sending, row.Status);
        Assert.Equal((otherAt, SendGateReasons.ChannelDisabled), (row.GateBlockedSince, row.GateBlockedReason));
        Assert.Equal([otherAt + Recheck], await JobsAsync(c, id));
        Assert.Contains(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal)
                                             && e.Message.Contains(SendGateReasons.ChannelDisabled, StringComparison.Ordinal));

        // A minute short of its own 24 hours: still paused. At 24 hours: the remaining recipients are skipped with channel-disabled.
        await RunJobAsync(c, id, otherAt.AddHours(24).AddMinutes(-1), open: false, logger);
        Assert.Equal(2, (await SendsAsync(c, id)).Count);
        Assert.Equal(otherAt, (await CampaignRowAsync(c, id)).GateBlockedSince);
        await RunJobAsync(c, id, otherAt.AddHours(24), open: false, logger);
        var sends = await SendsAsync(c, id);
        Assert.Equal(5, sends.Count);
        Assert.All(sends.Where(s => s.Status != CampaignSendStatus.Sent), s => Assert.Equal(SendGateReasons.ChannelDisabled, s.Error));
        Assert.Equal(3, sends.Count(s => s.Status == CampaignSendStatus.Skipped));
        Assert.Equal(CampaignStatus.Sent, (await CampaignRowAsync(c, id)).Status);
    }
}
