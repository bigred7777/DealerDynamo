using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Usage;

/// <summary>
/// Plan 4 Task 7 (spec 7.6, U-P4-2): sent units are metered per rooftop, channel and month (SMS in segments, email one per message); at
/// the allowance, automated and marketing sends are blocked at claim (essential ones only with <c>allowance.blockEssential</c>, system
/// texts never); 80% and 100% each alert once per period, also when two sends cross the boundary together, and again only after an
/// allowance raise puts usage back below the threshold (user decision 2).
/// </summary>
[Collection("platform")]
public sealed class AllowanceTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York (EST): inside the 08:00-21:00 window.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- doubles

    /// <summary>Zone Eastern (none with <paramref name="withZone"/> false) and a postal address.</summary>
    private sealed class FakeSettings(bool withZone = true) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct)
        {
            var values = new Dictionary<string, string> { [EmailFooter.PostalAddressKey] = "1 Main St, Springfield, IL 62701" };
            if (withZone)
                values[RooftopClock.SettingKey] = Eastern;
            return Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, values, [], new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));
        }

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
    }

    /// <summary>Records each SMS; reports <see cref="Segments"/> (null: none) and, with <see cref="Barrier"/>, waits until that many sends arrived.</summary>
    private sealed class RecordingSms : ISmsProvider
    {
        public List<OutboundSms> Calls { get; } = [];

        public int? Segments { get; set; }

        public int Barrier { get; set; }

        /// <summary>Thrown by every send instead of answering (an unknown outcome when it is a timeout).</summary>
        public Exception? Throw { get; set; }

        public SendLookupResult LookupResult { get; set; } = new SendLookupResult.Unknown();

        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            int count;
            lock (Calls)
            {
                Calls.Add(sms);
                count = Calls.Count;
            }

            if (Throw is not null)
                throw Throw;

            if (Barrier > 0)
            {
                if (count >= Barrier)
                    _all.TrySetResult();
                await _all.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }

            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"), Segments);
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            Task.FromResult(LookupResult);
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No email in these tests.");
    }

    // ---------------------------------------------------------------- helpers

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private sealed record Seeded(Guid TenantId, Guid A, Guid CustomerId, Guid ConversationId, string Sender, string Phone);

    /// <summary>A tenant whose rooftop A may send SMS (gate open, Logging provider), and a customer with a written SMS opt-in.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Allow");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        var sender = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", sender, "crm");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = Daytime.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
        });
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, a, null, Daytime.AddMinutes(-1), Ct);
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, customerId, conversationId, sender, phone);
    }

    private async Task<Guid> QueueAsync(Seeded s, MessagePurpose purpose, string body = "See you soon")
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var message = new Message
        {
            TenantId = s.TenantId, ConversationId = s.ConversationId, Direction = Direction.Outbound, FromAddress = s.Sender, ToAddress = s.Phone,
            Body = body, DeliveryStatus = DeliveryStatus.Queued, SentAt = Daytime.AddMinutes(-1), Purpose = purpose,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }

    private async Task GrantAsync(Guid tenantId, string key, string value, Guid? rooftopId = null)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, rooftopId, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", Ct));
    }

    private static UsageMeter Meter() => new(new FakeSettings(), NullLogger<UsageMeter>.Instance);

    private static AllowanceGate Gate() => new(Meter());

    private static MessageSender Sender(ISmsProvider sms, DateTime? now = null) =>
        CrmTestData.Sender(new FakeSettings(), new FixedTime(now ?? Daytime), sms, new NoEmail());

    private async Task<SendOutcome> SendAsync(Seeded s, Guid messageId, ISmsProvider sms)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await Sender(sms).SendAsync(db, messageId, Ct);
    }

    /// <summary>Meters as a send's settle does: one transaction, the add, save, commit.</summary>
    private async Task<UsageCrossing> MeterAsync(Guid tenantId, Guid? rooftopId, ProviderChannel channel, int units, DateTime? now = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        var crossing = await Meter().AddAsync(db, tenantId, rooftopId, channel, units, now ?? Daytime, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return crossing;
    }

    private async Task<string?> CheckAsync(Seeded s, MessagePurpose purpose, bool isSystem = false)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await Gate().CheckAsync(db, s.TenantId, s.A, ProviderChannel.Sms, purpose, isSystem, Daytime, Ct);
    }

    private async Task<List<MessageUsage>> UsageAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessageUsage>().AsNoTracking().OrderBy(u => u.Channel).ThenBy(u => u.PeriodStart).ToListAsync();
    }

    private async Task<int> SmsUnitsAsync(Guid tenantId, DateOnly? period = null)
    {
        var p = period ?? new DateOnly(2031, 1, 1);
        return (await UsageAsync(tenantId)).SingleOrDefault(u => u.Channel == ProviderChannel.Sms && u.PeriodStart == p)?.Units ?? 0;
    }

    private sealed record Alert(Guid? RooftopId, string Channel, int Threshold);

    /// <summary>The tenant's threshold events, by time, then threshold (one add's 80 and 100 alerts share a timestamp).</summary>
    private async Task<List<Alert>> AlertsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var rows = await db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == CrmEvents.UsageThreshold)
            .Select(m => new { m.PayloadJson, m.RooftopId, m.CreatedAt }).ToListAsync();
        return rows.Select(r =>
            {
                var e = JsonSerializer.Deserialize<UsageThresholdEvent>(r.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.Equal(r.RooftopId, e.RooftopId);
                return (r.CreatedAt, Alert: new Alert(e.RooftopId, e.Channel, e.Threshold));
            })
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Alert.Threshold).Select(x => x.Alert).ToList();
    }

    private async Task<List<AuditLog>> OpsNotesAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<AuditLog>().AsNoTracking().Where(a => a.Action == UsageMeter.ThresholdAuditAction).OrderBy(a => a.At).ToListAsync();
    }

    private async Task<(Message Message, List<string> Notes)> MessageAsync(Seeded s, Guid messageId)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var message = await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == messageId);
        var notes = await db.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body!).ToListAsync();
        return (message, notes);
    }

    // ---------------------------------------------------------------- tests

    [Theory]
    [InlineData(160, "", 1)]
    [InlineData(161, "", 2)]
    [InlineData(68, "😀", 1)] // 70 UTF-16 units with an emoji (a surrogate pair): one UCS-2 segment
    [InlineData(69, "😀", 2)] // 71 units
    [InlineData(159, "€", 2)] // 159 + an extension character (2 septets) = 161 septets
    [InlineData(306, "", 2)]
    [InlineData(307, "", 3)]
    [InlineData(158, "€", 1)] // exactly 160 septets
    [InlineData(0, "", 1)]
    public void Segments_gsm_ucs2_and_extension(int gsmChars, string tail, int expected)
    {
        var body = new string('a', gsmChars) + tail;
        Assert.Equal(expected, SmsSegments.Count(body));
    }

    [Fact]
    public void Segments_ucs2_concatenation_and_gsm_classification()
    {
        // 67-unit segments; an emoji straddling the 67th unit moves whole to the next segment.
        Assert.Equal(2, SmsSegments.Count(new string('a', 133) + "ж")); // 134 units (ж makes it UCS-2): 67 + 67
        Assert.Equal(3, SmsSegments.Count(new string('a', 134) + "ж")); // 135 units
        Assert.Equal(3, SmsSegments.Count(new string('a', 66) + "😀" + new string('a', 66))); // 66 | 😀 + 65 | 1
        // GSM-7: 306 septets, but the escape pair at septets 153-154 is not split: 152 | € + 151 | 1.
        Assert.Equal(3, SmsSegments.Count(new string('a', 152) + "€" + new string('a', 152)));
        Assert.Equal(2, SmsSegments.Count(new string('a', 151) + "€" + new string('a', 153)));
        Assert.True(SmsSegments.IsGsm7("Hello @ £5 {ok} ÄÖ"));
        Assert.False(SmsSegments.IsGsm7("Ça va? ç")); // lower-case ç is not GSM-7 (only Ç is)
    }

    [Fact]
    public async Task Automated_blocked_at_allowance_transactional_not()
    {
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "4");
        var sms = new RecordingSms { Segments = 2 };

        // Under the allowance: sent, metered with the provider's segment count.
        Assert.Null(await CheckAsync(s, MessagePurpose.Automated));
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Automated), sms));
        Assert.Equal(2, await SmsUnitsAsync(s.TenantId));

        // No provider count: computed from the body (161 GSM characters = 2 segments). Usage 4 = the allowance.
        sms.Segments = null;
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Marketing, new string('b', 161)), sms));
        Assert.Equal(4, await SmsUnitsAsync(s.TenantId));
        Assert.Equal(2, sms.Calls.Count);

        // At the allowance: automated and marketing are blocked at claim, with no provider call and one timeline note.
        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Automated));
        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Marketing));
        var automated = await QueueAsync(s, MessagePurpose.Automated);
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, automated, sms));
        Assert.Equal(2, sms.Calls.Count);
        var (message, notes) = await MessageAsync(s, automated);
        Assert.Equal((DeliveryStatus.Failed, 0), (message.DeliveryStatus, message.SendAttempt));
        Assert.Equal($"Sms message {automated} was not sent: {AllowanceGate.ExceededReason}.", Assert.Single(notes));

        // Transactional and conversational messages still go out (and are metered past the allowance).
        Assert.Null(await CheckAsync(s, MessagePurpose.Transactional));
        Assert.Null(await CheckAsync(s, MessagePurpose.Conversational));
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Transactional), sms));
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Conversational), sms));
        Assert.Equal(6, await SmsUnitsAsync(s.TenantId));

        // A contract change (a higher allowance at the rooftop, which overrides the tenant's) lifts the block.
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "100", s.A);
        Assert.Null(await CheckAsync(s, MessagePurpose.Automated));
    }

    [Fact]
    public async Task Block_essential_entitlement_blocks_transactional_not_system()
    {
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "1");
        await GrantAsync(s.TenantId, EntitlementKeys.AllowanceBlockEssential, "true");
        Assert.Null(await CheckAsync(s, MessagePurpose.Transactional));
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));

        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Transactional));
        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Conversational));
        Assert.Null(await CheckAsync(s, MessagePurpose.Transactional, isSystem: true));
        Assert.Null(await CheckAsync(s, MessagePurpose.Automated, isSystem: true));

        var sms = new RecordingSms();
        var transactional = await QueueAsync(s, MessagePurpose.Transactional);
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, transactional, sms));
        Assert.Empty(sms.Calls);
        Assert.Equal($"Sms message {transactional} was not sent: {AllowanceGate.ExceededReason}.", Assert.Single((await MessageAsync(s, transactional)).Notes));

        // A STOP confirmation over the allowance is still sent, and metered (in segments of the text sent).
        var stopped = FictionalPhone();
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var optOut = new ContactConsent
            {
                TenantId = s.TenantId, Channel = ContactChannel.Sms, ContactPoint = stopped, Status = ConsentStatus.OptOut, Source = "sms-keyword",
                CapturedAt = Daytime.AddMinutes(-1), Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:SMstop1",
            };
            db.Add(optOut);
            await db.SaveChangesAsync();
            consentId = optOut.Id;
        }

        var texts = CrmTestData.SystemTexts(new FakeSettings(), new FixedTime(Daytime), sms);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            Assert.Equal(SendOutcome.Sent, await texts.SendAsync(db,
                new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, s.A, ConsentId: consentId), Ct));
        }

        var sent = Assert.Single(sms.Calls);
        Assert.Equal(stopped, sent.To);
        Assert.Equal(1 + SmsSegments.Count(sent.Body), await SmsUnitsAsync(s.TenantId));
        // Already at 100%: no second alert.
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));
    }

    [Fact]
    public async Task Alerts_at_80_and_100_once_per_period()
    {
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        await GrantAsync(s.TenantId, EntitlementKeys.EmailMonthlyAllowance, "4");

        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 7));
        Assert.Empty(await AlertsAsync(s.TenantId));
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 5));
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));

        // One add crossing both thresholds of another channel: Crossed100, and both alerts.
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Email, 5));
        Assert.Equal(4, (await AlertsAsync(s.TenantId)).Count);

        // Raising the allowance mid-period re-arms the thresholds usage is now below (user decision 2): 16 of 1000 is under 800, so
        // crossing 800 alerts again (and 916 is still under 1000).
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "1000", s.A);
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 900));
        Assert.Equal(5, (await AlertsAsync(s.TenantId)).Count);

        // The period is the rooftop's month: 31 Jan 22:00 in New York (1 Feb 03:00 UTC) is still January.
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1, new DateTime(2031, 2, 1, 3, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(916, await SmsUnitsAsync(s.TenantId));

        // 1 Feb 01:00 in New York: a new period, which alerts again (rooftop allowance 1000: 800 is its 80%).
        var february = new DateTime(2031, 2, 1, 6, 0, 0, DateTimeKind.Utc);
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 800, february));
        Assert.Equal(800, await SmsUnitsAsync(s.TenantId, new DateOnly(2031, 2, 1)));
        Assert.Equal(916, await SmsUnitsAsync(s.TenantId));
        Assert.Equal(new Alert(s.A, "Sms", 80), (await AlertsAsync(s.TenantId))[^1]);

        // One ops note per alert, on the usage row, with ids, the channel, the threshold and the period only.
        var notes = await OpsNotesAsync(s.TenantId);
        Assert.Equal(6, notes.Count);
        var usage = await UsageAsync(s.TenantId);
        Assert.All(notes, n => Assert.Contains(usage, u => u.Id == n.EntityId));
        Assert.All(notes, n => Assert.Equal(nameof(MessageUsage), n.EntityType));
        using var last = JsonDocument.Parse(notes[^1].AfterJson!);
        Assert.Equal(s.A, last.RootElement.GetProperty("rooftopId").GetGuid());
        Assert.Equal("Sms", last.RootElement.GetProperty("channel").GetString());
        Assert.Equal(80, last.RootElement.GetProperty("threshold").GetInt32());
        Assert.Equal("2031-02-01", last.RootElement.GetProperty("periodStart").GetString());
        Assert.Equal(4, last.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public async Task Concurrent_sends_at_boundary_alert_once()
    {
        // Review Focus 5. Two sends claimed together just under the allowance: both pass the gate (the check is not a reservation), and
        // both providers answer only once both were called, so both outcomes race on the meter. Exactly one of them crosses 100%.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 9));
        var first = await QueueAsync(s, MessagePurpose.Automated, "one");
        var second = await QueueAsync(s, MessagePurpose.Automated, "two");
        var sms = new RecordingSms { Barrier = 2 };

        var outcomes = await Task.WhenAll(Task.Run(() => SendAsync(s, first, sms)), Task.Run(() => SendAsync(s, second, sms)));
        Assert.Equal([SendOutcome.Sent, SendOutcome.Sent], outcomes);
        var units = await SmsUnitsAsync(s.TenantId);
        Assert.Equal(11, units);
        Assert.True(units - 10 <= 1, "the overshoot is at most one message's units");
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));
        // The next automated send is blocked.
        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Automated));

        // The meter on its own, many adds at once from 0 (allowance 5): exactly one Crossed80 and one Crossed100, nothing lost.
        var t = await SeedAsync();
        await GrantAsync(t.TenantId, EntitlementKeys.SmsMonthlyAllowance, "5");
        var crossings = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => MeterAsync(t.TenantId, t.A, ProviderChannel.Sms, 1))));
        Assert.Equal(1, crossings.Count(c => c == UsageCrossing.Crossed80));
        Assert.Equal(1, crossings.Count(c => c == UsageCrossing.Crossed100));
        Assert.Equal(10, await SmsUnitsAsync(t.TenantId));
        Assert.Single(await UsageAsync(t.TenantId));
        Assert.Equal(2, (await AlertsAsync(t.TenantId)).Count);
        Assert.Equal(2, (await OpsNotesAsync(t.TenantId)).Count);
    }

    [Fact]
    public async Task Raised_allowance_rearms_80_when_usage_is_back_below_it()
    {
        // User decision 2: 80% of 10 alerted, then the allowance is raised to 1000 mid-period. Usage (8) is under the new 80% (800),
        // so the threshold is re-armed: crossing 800 alerts again, exactly once.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 8));
        var firstStamp = (await UsageAsync(s.TenantId)).Single().Alerted80At;
        Assert.NotNull(firstStamp);

        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "1000", s.A);
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 791));
        // Not crossed yet: the stamp is untouched by an add that stays under the threshold.
        Assert.Equal(firstStamp, (await UsageAsync(s.TenantId)).Single().Alerted80At);
        var later = Daytime.AddHours(1);
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1, later));
        Assert.Equal(later, (await UsageAsync(s.TenantId)).Single().Alerted80At);
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 80)], await AlertsAsync(s.TenantId));
        Assert.Equal(2, (await OpsNotesAsync(s.TenantId)).Count);

        // 100% was never alerted: reaching 1000 alerts it once.
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 199));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(3, (await AlertsAsync(s.TenantId)).Count);
    }

    [Fact]
    public async Task Raised_allowance_with_usage_still_at_80_does_not_alert_80_again()
    {
        // 9 of 10 alerted 80%. Raised to 11: the new 80% is 9 (rounded up) and usage is at it, so 80% stays alerted.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 9));
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "11", s.A);
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        // 100% had never alerted: 11 of 11 alerts it.
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));
    }

    [Fact]
    public async Task Raised_allowance_rearms_100_when_usage_is_back_below_it()
    {
        // 10 of 10 alerted both. Raised to 1000: both thresholds are re-armed, and each alerts again when crossed.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 10));
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "1000", s.A);
        Assert.Equal(UsageCrossing.Crossed80, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 989));
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(
            [new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100), new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)],
            await AlertsAsync(s.TenantId));
        Assert.Equal(4, (await OpsNotesAsync(s.TenantId)).Count);
    }

    [Fact]
    public async Task Raised_allowance_with_usage_still_at_100_does_not_alert_again()
    {
        // 12 of 10 alerted both. Raised to 12: usage is at the new allowance (and past its 80%), so neither alerts again.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 12));
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "12", s.A);
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 5));
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));
    }

    [Fact]
    public async Task Concurrent_recrossing_after_a_raise_alerts_once()
    {
        // 10 of 10 alerted both; raised to 20 (80% = 16). Ten concurrent adds of 1 take usage from 10 to 20: the atomic before/after
        // values give exactly one Crossed80 (the add that reaches 16) and one Crossed100 (the add that reaches 20).
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "10");
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 10));
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "20", s.A);
        var crossings = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1))));
        Assert.Equal(1, crossings.Count(c => c == UsageCrossing.Crossed80));
        Assert.Equal(1, crossings.Count(c => c == UsageCrossing.Crossed100));
        Assert.Equal(20, await SmsUnitsAsync(s.TenantId));
        Assert.Equal(4, (await AlertsAsync(s.TenantId)).Count);
        Assert.Equal(4, (await OpsNotesAsync(s.TenantId)).Count);
    }

    [Fact]
    public async Task Zero_allowance_means_unlimited()
    {
        var s = await SeedAsync();
        // sms.included is true (EnableMessagingAsync) and sms.monthlyAllowance is the catalog default, 0: unlimited.
        Assert.Equal("0", EntitlementCatalog.All[EntitlementKeys.SmsMonthlyAllowance].Default);
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 100_000));
        Assert.Null(await CheckAsync(s, MessagePurpose.Automated));
        Assert.Null(await CheckAsync(s, MessagePurpose.Marketing));

        await GrantAsync(s.TenantId, EntitlementKeys.AllowanceBlockEssential, "true");
        Assert.Null(await CheckAsync(s, MessagePurpose.Transactional));
        var sms = new RecordingSms();
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Automated), sms));
        Assert.Equal(100_001, await SmsUnitsAsync(s.TenantId));
        Assert.Empty(await AlertsAsync(s.TenantId));
        Assert.Empty(await OpsNotesAsync(s.TenantId));

        // An explicit 0 at the rooftop over a tenant allowance is unlimited too.
        var t = await SeedAsync();
        await GrantAsync(t.TenantId, EntitlementKeys.SmsMonthlyAllowance, "1");
        await GrantAsync(t.TenantId, EntitlementKeys.SmsMonthlyAllowance, "0", t.A);
        Assert.Equal(UsageCrossing.None, await MeterAsync(t.TenantId, t.A, ProviderChannel.Sms, 5));
        Assert.Null(await CheckAsync(t, MessagePurpose.Automated));
    }

    [Fact]
    public async Task Dealer_owned_allowance_warns_but_never_blocks()
    {
        // Plan 5 Task 7: the dealer pays its own provider, so the allowance never blocks a send; usage is still metered and still alerts.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "2");
        await GrantAsync(s.TenantId, EntitlementKeys.AllowanceBlockEssential, "true");
        await GrantAsync(s.TenantId, EntitlementKeys.SmsDealerOwnedAccount, "true");

        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 3));
        Assert.Null(await CheckAsync(s, MessagePurpose.Automated));
        Assert.Null(await CheckAsync(s, MessagePurpose.Marketing));
        Assert.Null(await CheckAsync(s, MessagePurpose.Transactional));

        // A send past the allowance goes out and is metered; the 100% alert was raised once.
        var sms = new RecordingSms();
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, await QueueAsync(s, MessagePurpose.Automated), sms));
        Assert.Single(sms.Calls);
        Assert.Equal(4, await SmsUnitsAsync(s.TenantId));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1));
        Assert.Equal([new Alert(s.A, "Sms", 80), new Alert(s.A, "Sms", 100)], await AlertsAsync(s.TenantId));

        // The other channel is not dealer-owned: its allowance still blocks.
        await GrantAsync(s.TenantId, EntitlementKeys.EmailMonthlyAllowance, "1");
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Email, 1));
        await using var db = TenantScope.Create(Sql, s.TenantId);
        Assert.Equal(AllowanceGate.ExceededReason,
            await Gate().CheckAsync(db, s.TenantId, s.A, ProviderChannel.Email, MessagePurpose.Automated, false, Daytime, Ct));
    }

    /// <summary>Adds a non-disabled tenant-level SMS connection of <paramref name="ownership"/> (Draft, no secret: the mode rule counts it).</summary>
    private async Task AddSmsConnectionAsync(Guid tenantId, ConnectionOwnership ownership)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ProviderConnection
        {
            TenantId = tenantId, Provider = ProviderKind.Twilio, Channel = ProviderChannel.Sms, Ownership = ownership,
            ConfigJson = ownership == ConnectionOwnership.Dealer ? """{"accountSid":"ACtest00000000000000000000000b2b2"}""" : "{}",
            Status = ProviderConnectionStatus.Draft,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Entitlement_granted_on_a_live_managed_channel_does_not_stop_the_allowance_blocking()
    {
        // Final review B2 (ruling R14: the connection decides): a platform-managed SMS connection exists, so granting sms.dealerOwnedAccount
        // does not make the channel dealer-owned; the platform still pays, so the allowance still blocks.
        var s = await SeedAsync();
        await AddSmsConnectionAsync(s.TenantId, ConnectionOwnership.Platform);
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "2");
        await GrantAsync(s.TenantId, EntitlementKeys.SmsDealerOwnedAccount, "true");
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 2));

        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Automated));
        Assert.Equal(AllowanceGate.ExceededReason, await CheckAsync(s, MessagePurpose.Marketing));
    }

    [Fact]
    public async Task Entitlement_period_ending_on_a_dealer_owned_channel_does_not_start_blocking()
    {
        // Final review B2: the dealer-owned SMS connection decides; the entitlement's period ending (it permitted creating the connection)
        // must not start blocking sends the dealer pays for.
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "2");
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using (var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString))
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.GrantAsync(ops, s.TenantId, null, EntitlementKeys.SmsDealerOwnedAccount, "true",
                CrmTestData.EntitledSince, Daytime.AddDays(-1), "TEST-CONTRACT", "test", Ct));
        await AddSmsConnectionAsync(s.TenantId, ConnectionOwnership.Dealer);
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 3));

        Assert.Null(await CheckAsync(s, MessagePurpose.Automated));
        Assert.Null(await CheckAsync(s, MessagePurpose.Marketing));
    }

    [Fact]
    public async Task Unknown_outcome_is_metered_only_when_the_reaper_settles_it_sent()
    {
        // The meter sits on the Sent transition: a claim, a failure or an unknown outcome counts nothing; the reaper's Found counts once.
        var s = await SeedAsync();
        var sms = new RecordingSms { Throw = new TimeoutException() };
        var messageId = await QueueAsync(s, MessagePurpose.Conversational, new string('c', 200)); // 2 segments
        Assert.Equal(SendOutcome.Unknown, await SendAsync(s, messageId, sms));
        Assert.Equal(0, await SmsUnitsAsync(s.TenantId));

        sms.LookupResult = new SendLookupResult.Found("SMfound1");
        var later = Daytime.AddMinutes(30);
        var reaper = new SendReaperJobHandler(Sender(sms, later), CrmTestData.SystemTexts(new FakeSettings(), new FixedTime(later), sms),
            new MessagingProviderAdapters(sms, new NoEmail(), CrmTestData.NoAdapters), new SendOptions(), new FixedTime(later),
            NullLogger<SendReaperJobHandler>.Instance);
        for (var run = 0; run < 2; run++)
        {
            await using var db = TenantScope.Create(Sql, s.TenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            await reaper.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), s.TenantId, CrmEvents.MessageReapJob, messageId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s, messageId)).Message.DeliveryStatus);
        Assert.Equal(2, await SmsUnitsAsync(s.TenantId));

        // A provider refusal is not metered either.
        sms.Throw = new ProviderSendException(ProviderFailureKind.Permanent, "test-refused");
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, await QueueAsync(s, MessagePurpose.Conversational), sms));
        Assert.Equal(2, await SmsUnitsAsync(s.TenantId));
    }

    private sealed class CountingEmail : IEmailProvider
    {
        public int Calls;

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProviderSendResult("em-" + Guid.NewGuid().ToString("N")));
        }
    }

    [Fact]
    public async Task Campaign_skips_recipients_at_allowance_without_cancelling()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "AllowCamp");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a], ContactChannel.Email);
        await GrantAsync(tenantId, EntitlementKeys.EmailMonthlyAllowance, "1");
        Guid campaignId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var template = new MessageTemplate { TenantId = tenantId, Name = "Spring", Channel = ContactChannel.Email, Subject = "Spring", Body = "<p>Hi</p>" };
            db.Add(template);
            var campaign = new Campaign
            {
                TenantId = tenantId, RooftopId = a, Name = "Spring", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
                MessageTemplateId = template.Id, AudienceAllRooftops = true, SegmentDefinitionJson = "{}",
            };
            db.Add(campaign);
            for (var i = 0; i < 3; i++)
            {
                var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = "F" + i, LastName = "L" + i };
                db.Add(customer);
                db.Add(new CustomerEmail
                {
                    TenantId = tenantId, CustomerId = customer.Id, Address = $"c{i}-{Guid.NewGuid():N}@customer.example", Label = ContactLabel.Home, IsPrimary = true,
                });
                db.Add(new CampaignAudience { TenantId = tenantId, CampaignId = campaign.Id, CustomerId = customer.Id });
            }

            await db.SaveChangesAsync();
            campaignId = campaign.Id;
        }

        var settings = new FakeSettings();
        var time = new FixedTime(Daytime);
        var email = new CountingEmail();
        var messages = CrmTestData.Messages(settings, time, new RecordingSms(), email);
        var handler = new CampaignSendJobHandler(messages, CrmTestData.Resolver(settings, time, new RecordingSms(), email), CrmTestData.Allowance(settings),
            CrmTestData.Tokens(), settings, time, new CampaignSendOptions { BatchTimeBudget = TimeSpan.FromTicks(1) }, NullLogger<CampaignSendJobHandler>.Instance);

        async Task RunAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        async Task<List<CampaignSend>> SendsAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            return await db.Set<CampaignSend>().AsNoTracking().Where(x => x.CampaignId == campaignId).ToListAsync();
        }

        // Under the allowance: the first batch (one recipient) is queued.
        await RunAsync();
        var first = Assert.Single(await SendsAsync());
        Assert.Equal(CampaignSendStatus.Sent, first.Status);

        // The allowance is used up before the next batch: its recipients are skipped with the reason, nothing is queued, and the campaign
        // finishes normally (it is not cancelled).
        Assert.Equal(UsageCrossing.Crossed100, await MeterAsync(tenantId, a, ProviderChannel.Email, 1));
        await RunAsync();
        var skipped = (await SendsAsync()).Where(x => x.Id != first.Id).ToList();
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, x => Assert.Equal((CampaignSendStatus.Skipped, AllowanceGate.ExceededReason, (Guid?)null), (x.Status, x.Error, x.MessageId)));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(1, await db.Set<Message>().CountAsync(m => m.Direction == Direction.Outbound));
            var campaign = await db.Set<Campaign>().AsNoTracking().SingleAsync(c => c.Id == campaignId);
            Assert.Equal(CampaignStatus.Sent, campaign.Status);
            // User decision Q1 pauses a campaign only for the sending gate; the allowance still skips (an earlier ruling).
            Assert.Null(campaign.GateBlockedSince);
        }
    }

    // ---------------------------------------------------------------- fix round 1 (M2): metering never blocks Sent

    [Fact]
    public async Task Stop_confirmation_without_zone_is_sent_and_metered_in_utc_period()
    {
        var s = await SeedAsync();
        await GrantAsync(s.TenantId, EntitlementKeys.SmsMonthlyAllowance, "100");
        var stopped = FictionalPhone();
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var optOut = new ContactConsent
            {
                TenantId = s.TenantId, Channel = ContactChannel.Sms, ContactPoint = stopped, Status = ConsentStatus.OptOut, Source = "sms-keyword",
                CapturedAt = Daytime.AddMinutes(-1), Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:SMstop2",
            };
            db.Add(optOut);
            await db.SaveChangesAsync();
            consentId = optOut.Id;
        }

        // 1 Feb 03:00 UTC: still January in New York, but no zone is configured, so the UTC month (February) is used.
        var at = new DateTime(2031, 2, 1, 3, 0, 0, DateTimeKind.Utc);
        var sms = new RecordingSms();
        var texts = CrmTestData.SystemTexts(new FakeSettings(withZone: false), new FixedTime(at), sms);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            Assert.Equal(SendOutcome.Sent, await texts.SendAsync(db,
                new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, s.A, ConsentId: consentId), Ct));
        }

        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<SystemSmsRequest>().AsNoTracking().SingleAsync();
            Assert.Equal((DateTime?)at, row.SentAt);
        }

        var usage = Assert.Single(await UsageAsync(s.TenantId));
        Assert.Equal((new DateOnly(2031, 2, 1), SmsSegments.Count(Assert.Single(sms.Calls).Body)), (usage.PeriodStart, usage.Units));
    }

    [Fact]
    public async Task Malformed_allowance_entitlement_does_not_block_sent()
    {
        var s = await SeedAsync();
        // A stored value the catalog's type check would refuse (written around EntitlementService, as a bad migration or manual fix could).
        await using (var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString))
        {
            ops.Add(new TenantEntitlement
            {
                TenantId = s.TenantId, Key = EntitlementKeys.SmsMonthlyAllowance, Value = "lots", EffectiveFrom = CrmTestData.EntitledSince,
                ContractRef = "TEST-CONTRACT", Reason = "test",
            });
            await ops.SaveChangesAsync();
        }

        // The gate fails open, the send ends Sent, and its units are still counted, with no crossing.
        Assert.Null(await CheckAsync(s, MessagePurpose.Marketing));
        var sms = new RecordingSms { Segments = 3 };
        var messageId = await QueueAsync(s, MessagePurpose.Automated);
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, messageId, sms));
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s, messageId)).Message.DeliveryStatus);
        Assert.Equal(3, await SmsUnitsAsync(s.TenantId));
        Assert.Equal(UsageCrossing.None, await MeterAsync(s.TenantId, s.A, ProviderChannel.Sms, 1000));
        Assert.Empty(await AlertsAsync(s.TenantId));
    }
}
