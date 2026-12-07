using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Messaging.Sending;

/// <summary>
/// Plan 4 Task 9 (spec 7.1, global constraint): every SMS carries a validity period, the seconds left before the recipient's quiet hours
/// (strictest zone); with less than 60 s left the send is deferred like one inside quiet hours.
/// </summary>
[Collection("platform")]
public sealed class ValidityPeriodTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private SqlServerFixture Sql => platform.Sql;

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = Eastern }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed class CapturingSms : ISmsProvider
    {
        public List<OutboundSms> Sent { get; } = [];

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Sent.Add(sms);
            return Task.FromResult(new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N")));
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No email expected.");
    }

    /// <summary>A Queued SMS of <paramref name="purpose"/> to a customer with a written, dealer-captured opt-in (Logging provider).</summary>
    private async Task<(Guid TenantId, Guid MessageId)> SeedAsync(MessagePurpose purpose)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Vp");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        var sender = "+1555" + Random.Shared.Next(2_000_000, 9_999_999);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", sender, "crm");
        var phone = "+1555" + Random.Shared.Next(2_000_000, 9_999_999);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
            CapturedBy = ConsentCapturedBy.Dealer,
        });
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, a, null, DateTime.UtcNow, Ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = phone,
            Body = "Hello", DeliveryStatus = DeliveryStatus.Queued, SentAt = DateTime.UtcNow, Purpose = purpose,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return (tenantId, message.Id);
    }

    [Fact]
    public async Task Claim_passes_seconds_until_quiet_hours_as_validity_period()
    {
        var (tenantId, messageId) = await SeedAsync(MessagePurpose.Conversational);
        var sms = new CapturingSms();
        // 12:00 EDT: nine hours before 21:00 EDT (the only zone: the fictional 555 number maps to none).
        var noon = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Sent, await CrmTestData.Sender(new FakeSettings(), new FixedTime(noon), sms, new NoEmail()).SendAsync(db, messageId, Ct));
        Assert.Equal(9 * 3600, Assert.Single(sms.Sent).ValidityPeriodSeconds);
    }

    [Theory]
    [InlineData(MessagePurpose.Automated)]
    [InlineData(MessagePurpose.Conversational)]
    public async Task Claim_with_under_60_seconds_left_is_deferred(MessagePurpose purpose)
    {
        var (tenantId, messageId) = await SeedAsync(purpose);
        var sms = new CapturingSms();
        // 20:59:30 EDT: inside the window, but only 30 s are left.
        var late = new DateTime(2026, 7, 2, 0, 59, 30, DateTimeKind.Utc);
        await using (var db = TenantScope.Create(Sql, tenantId))
            await CrmTestData.Sender(new FakeSettings(), new FixedTime(late), sms, new NoEmail()).SendAsync(db, messageId, Ct);

        Assert.Empty(sms.Sent);
        await using var check = TenantScope.Create(Sql, tenantId);
        var message = await check.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == messageId);
        if (purpose == MessagePurpose.Automated)
        {
            // Rescheduled for the next opening, 08:00 EDT.
            Assert.Equal(DeliveryStatus.Queued, message.DeliveryStatus);
            var due = await Db.QueryAsync(Sql.AdminConnectionString,
                "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
                ("@t", tenantId), ("@k", CrmEvents.MessageSendJob), ("@r", messageId));
            Assert.Equal(new DateTime(2026, 7, 2, 12, 0, 0, DateTimeKind.Utc), (DateTime)Assert.Single(due)[0]!);
        }
        else
            Assert.Equal(DeliveryStatus.Failed, message.DeliveryStatus); // a manual message is not held overnight (Plan 3 rule)
    }

    [Fact]
    public void Time_until_close_uses_the_strictest_zone()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        var window = QuietHoursWindow.Default;
        // 12:00 EDT = 09:00 PDT: Eastern closes first (9 h), even though Pacific has 12 h left.
        var noon = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromHours(9), QuietHours.TimeUntilClose(noon, window, [pacific, eastern]));
        // Outside the window in one zone (07:00 PDT): no time left at all.
        Assert.Null(QuietHours.TimeUntilClose(new DateTime(2026, 7, 1, 14, 0, 0, DateTimeKind.Utc), window, [pacific, eastern]));
    }
}
