using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging;

/// <summary>
/// Plan 5 Task 5: an inbound message from an unknown or ambiguous sender while the dealer is Suspended is stored as a Held raw lead
/// (under the same tenant-row lock as lead intake), and when the release job lets it go on reactivation the lead is processed late and
/// the customer's message is attached to their conversation exactly once (resends while held or before release add nothing).
/// </summary>
[Collection("platform")]
public sealed class InactiveInboundTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private SqlServerFixture Sql => platform.Sql;

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = "Eastern Standard Time" }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed record Services(InboundMessageService Inbound, LeadReceivedHandler Handler);

    private static Services Build(ILoggerFactory? loggers = null)
    {
        loggers ??= NullLoggerFactory.Instance;
        var time = TimeProvider.System;
        var settings = new FakeSettings();
        var customers = new CustomerService(time);
        var stopper = new NoOpEnrollmentStopper();
        var revocations = new RevocationService(customers, settings, stopper, time, loggers.CreateLogger<RevocationService>());
        var processor = new LeadProcessor(customers, new LeadRouter(), new EnrollmentService(time, loggers.CreateLogger<EnrollmentService>()), settings, time,
            loggers.CreateLogger<LeadProcessor>());
        var inbound = new InboundMessageService(customers, new LeadIntake(time), processor, revocations, stopper, time, loggers.CreateLogger<InboundMessageService>());
        return new Services(inbound, new LeadReceivedHandler(processor, inbound, loggers.CreateLogger<LeadReceivedHandler>(), time));
    }

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private const string OurNumber = "+15550000001";
    private const string OurEmail = "crm@dealer.example";

    private async Task<InboundResult> SendAsync(Services sv, Guid tenantId, Guid rooftopId, ContactChannel channel, string from, string body, string id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return channel == ContactChannel.Sms
            ? await sv.Inbound.HandleSmsAsync(db, rooftopId, new InboundSms(from, OurNumber, body, id), Ct)
            : await sv.Inbound.HandleEmailAsync(db, rooftopId, OurEmail, new InboundEmail(from, [OurEmail], "Hello", body, id), Ct);
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private Task<List<OutboxMessage>> OutboxAsync(Guid tenantId, string routingKey) =>
        ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == routingKey)
            .OrderBy(m => m.OccurredAt).ThenBy(m => m.Id).ToListAsync());

    private Task<List<Message>> InboundAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Inbound).OrderBy(m => m.SentAt).ToListAsync());

    private Task<List<LeadRawPayload>> RawAsync(Guid tenantId) => ReadAsync(tenantId, db => db.Set<LeadRawPayload>().AsNoTracking().ToListAsync());

    private async Task RunReleaseAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await new HeldLeadReleaseJobHandler(TimeProvider.System, NullLogger<HeldLeadReleaseJobHandler>.Instance).HandleAsync(
            new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.ReleaseHeldLeadsJob, tenantId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Runs the consumer over every <c>crm.lead.received</c> in the outbox as ConsumerHost does, <paramref name="times"/> times each.</summary>
    private async Task ConsumeLeadsAsync(Guid tenantId, LeadReceivedHandler handler, int times = 1)
    {
        foreach (var row in await OutboxAsync(tenantId, CrmEvents.LeadReceived))
        {
            for (var i = 0; i < times; i++)
            {
                await using var db = TenantScope.Create(Sql, tenantId);
                await using var tx = await db.Database.BeginTransactionAsync();
                await handler.HandleAsync(new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId,
                    row.OccurredAt, JsonDocument.Parse(row.PayloadJson).RootElement.Clone()), db, Ct);
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
        }
    }

    [Theory]
    [InlineData(ContactChannel.Sms)]
    [InlineData(ContactChannel.Email)]
    public async Task Held_message_is_attached_once_on_release(ContactChannel channel)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var capture = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var sv = Build(loggers);
        var from = channel == ContactChannel.Sms ? FictionalPhone() : $"new{Guid.NewGuid():N}@customer.example";
        const string body = "Is the blue sedan still available?";
        var id = "P" + Guid.NewGuid().ToString("N");

        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, channel, from, body, id)).Outcome);
        Assert.Equal(InboundOutcome.Duplicate, (await SendAsync(sv, tenantId, a, channel, from, body, id)).Outcome); // resent while held
        var raw = Assert.Single(await RawAsync(tenantId));
        Assert.Equal(LeadRawPayloadStatus.Held, raw.ProcessingStatus);

        // Reactivated, the release not run yet: a resend still adds nothing (the held row is the message's record).
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        Assert.Equal(InboundOutcome.Duplicate, (await SendAsync(sv, tenantId, a, channel, from, body, id)).Outcome);
        Assert.Single(await RawAsync(tenantId));
        Assert.Empty(await InboundAsync(tenantId));

        // Released: a lead arriving late, processed once, with the message in the new customer's conversation once (redelivered event too).
        await RunReleaseAsync(tenantId);
        await ConsumeLeadsAsync(tenantId, sv.Handler, times: 2);

        Assert.Equal(LeadRawPayloadStatus.Processed, Assert.Single(await RawAsync(tenantId)).ProcessingStatus);
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal((raw.Id, LeadStatus.New), (lead.RawPayloadId, lead.Status));
        var message = Assert.Single(await InboundAsync(tenantId));
        Assert.Equal((body, from, id, DeliveryStatus.Received), (message.Body, message.FromAddress, message.ProviderMessageId, message.DeliveryStatus));
        Assert.Equal(raw.ReceivedAt, message.SentAt, TimeSpan.FromMilliseconds(5)); // when the customer sent it, not when it was released
        var conversation = await ReadAsync(tenantId, db => db.Set<Conversation>().AsNoTracking().SingleAsync(c => c.Id == message.ConversationId));
        Assert.Equal((lead.CustomerId, channel, (Guid?)a), (conversation.CustomerId, conversation.Channel, conversation.RooftopId));
        var received = Assert.Single(await OutboxAsync(tenantId, CrmEvents.MessageReceived));
        Assert.Equal(message.Id, JsonDocument.Parse(received.PayloadJson).RootElement.GetProperty("messageId").GetGuid());
        Assert.Single(await OutboxAsync(tenantId, CrmEvents.LeadCreated));

        // Resent after release: absorbed. The next message is matched to the customer the release created.
        Assert.Equal(InboundOutcome.Duplicate, (await SendAsync(sv, tenantId, a, channel, from, body, id)).Outcome);
        var next = await SendAsync(sv, tenantId, a, channel, from, "hello?", "P" + Guid.NewGuid().ToString("N"));
        Assert.Equal((InboundOutcome.Appended, (Guid?)lead.CustomerId), (next.Outcome, next.CustomerId));
        Assert.Equal(2, (await InboundAsync(tenantId)).Count);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));

        Assert.DoesNotContain(capture.Entries, e => e.AllText.Contains("blue sedan", StringComparison.Ordinal) || e.AllText.Contains(from, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Two_held_messages_from_one_number_end_in_one_conversation()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();
        var from = FictionalPhone();

        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "first", "P1" + Guid.NewGuid().ToString("N"))).Outcome);
        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "second", "P2" + Guid.NewGuid().ToString("N"))).Outcome);

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        await RunReleaseAsync(tenantId);
        await ConsumeLeadsAsync(tenantId, sv.Handler);

        // Released in arrival order, as an active dealer would have handled them: the first makes the lead and customer, the second is
        // matched to that customer and appended (no second lead, no second customer); both texts in one thread, both rows processed.
        var messages = await InboundAsync(tenantId);
        Assert.Equal(["first", "second"], messages.Select(m => m.Body));
        Assert.Single(messages.Select(m => m.ConversationId).Distinct());
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(LeadStatus.New, lead.Status);
        Assert.Equal(lead.CustomerId, await ReadAsync(tenantId, db => db.Set<Conversation>().Select(c => c.CustomerId).SingleAsync()));
        Assert.All(await RawAsync(tenantId), r => Assert.Equal(LeadRawPayloadStatus.Processed, r.ProcessingStatus));
        Assert.Equal(2, (await OutboxAsync(tenantId, CrmEvents.MessageReceived)).Count);

        // Redelivered: nothing more.
        await ConsumeLeadsAsync(tenantId, sv.Handler);
        Assert.Equal(2, (await InboundAsync(tenantId)).Count);
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
    }

    [Fact]
    public async Task Ambiguous_sender_while_suspended_is_held_and_flagged_on_release()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        var shared = FictionalPhone();
        var one = await CrmTestData.CustomerAsync(Sql, tenantId, "One", "Shared", phones: [shared]);
        var two = await CrmTestData.CustomerAsync(Sql, tenantId, "Two", "Shared", phones: [shared]);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();

        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, shared, "trade-ins?", "P" + Guid.NewGuid().ToString("N"))).Outcome);
        Assert.Empty(await InboundAsync(tenantId));

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        await RunReleaseAsync(tenantId);
        await ConsumeLeadsAsync(tenantId, sv.Handler);

        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.DoesNotContain(lead.CustomerId, new[] { one, two });
        Assert.True(await ReadAsync(tenantId, db => db.Set<Customer>().Where(c => c.Id == lead.CustomerId).Select(c => c.PossibleDuplicate).SingleAsync()));
        Assert.Equal("trade-ins?", Assert.Single(await InboundAsync(tenantId)).Body);
    }

    [Fact]
    public async Task Tier3_phrase_in_a_held_message_is_flagged_on_release()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();
        var from = FictionalPhone();

        await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "please stop calling, text me instead", "P" + Guid.NewGuid().ToString("N"));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<PossibleRevocation>().CountAsync()));

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        await RunReleaseAsync(tenantId);
        await ConsumeLeadsAsync(tenantId, sv.Handler);

        var flag = await ReadAsync(tenantId, db => db.Set<PossibleRevocation>().AsNoTracking().SingleAsync());
        Assert.Equal((ContactChannel.Sms, from, PossibleRevocationStatus.Open), (flag.Channel, flag.ContactPoint, flag.Status));
    }
}
