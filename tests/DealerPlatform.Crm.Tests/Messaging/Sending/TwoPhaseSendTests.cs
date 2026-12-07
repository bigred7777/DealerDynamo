using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 4 Task 1: the two-phase send (claim, provider call, outcome).</summary>
[Collection("platform")]
public sealed class TwoPhaseSendTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>12:00 EDT: inside the default 08:00-21:00 window.</summary>
    private static readonly DateTime Noon = new(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- doubles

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

    /// <summary>Counts calls; each call runs the next scripted step (none left: accepted).</summary>
    private sealed class ScriptedSms(params Func<OutboundSms, Task>[] steps) : ISmsProvider
    {
        private int _calls;

        public int Calls => _calls;

        public async Task<ProviderSendResult> SendAsync(OutboundSms sms, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call <= steps.Length)
                await steps[call - 1](sms);
            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"));
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(OutboundEmail email, CancellationToken ct) => throw new InvalidOperationException("No email expected.");
    }

    private sealed class RecordingStopper : IEnrollmentStopper
    {
        public List<(Guid CustomerId, string Reason, bool AutoOnly)> Stops { get; } = [];

        public Task StopForCustomerAsync(PlatformDbContext db, Guid customerId, string reason, bool autoOnly, CancellationToken ct)
        {
            Stops.Add((customerId, reason, autoOnly));
            return Task.CompletedTask;
        }
    }

    /// <summary>A sender whose first outcome fails to commit (thrown before its transaction does anything).</summary>
    private sealed class OutcomeFailsOnce(ISmsProvider sms) : MessageSender(
        new FakeSettings(), new NoEmail(), sms,
        new RevocationService(new CustomerService(new FixedTime(Noon)), new FakeSettings(), new NoOpEnrollmentStopper(), new FixedTime(Noon),
            NullLogger<RevocationService>.Instance),
        new SendOptions(), new FixedTime(Noon), NullLogger<MessageSender>.Instance)
    {
        private int _calls;

        public override Task<SendOutcome> RecordOutcomeAsync(
            PlatformDbContext db, Guid messageId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("Commit failed.")
                : base.RecordOutcomeAsync(db, messageId, attempt, result, failure, ct);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(Guid TenantId, Guid RooftopId, Guid CustomerId, string Phone, Guid MessageId);

    /// <summary>A tenant, a customer with a written SMS opt-in and one Queued conversational SMS to them.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Send");
        // A fictional (+1 555) number: the time-zone mapper answers Etc/Unknown, so only the rooftop's zone counts.
        var phone = "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = Noon.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
        });
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, a, null, Noon.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = "+15550000000", ToAddress = phone,
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1), Purpose = MessagePurpose.Conversational,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, customerId, phone, message.Id);
    }

    private static MessageSender Sender(ISmsProvider sms, RecordingStopper? stopper = null) =>
        CrmTestData.Sender(new FakeSettings(), new FixedTime(Noon), sms, new NoEmail(), stopper: stopper);

    private static MessageService Service(MessageSender sender) =>
        new(new FakeSettings(), sender, CrmTestData.Tokens(), new FixedTime(Noon), NullLogger<MessageService>.Instance);

    /// <summary>Delivers <c>crm.message.queued</c> as ConsumerHost does: one transaction on the host's context, handler, save, commit.</summary>
    private async Task HandleQueuedAsync(Guid tenantId, Guid messageId, MessageService service)
    {
        var handler = new MessageQueuedHandler(service);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.MessageQueued, CrmEvents.MessageQueued, tenantId, null, Guid.NewGuid(), DateTime.UtcNow,
            JsonSerializer.SerializeToElement(new MessageQueuedEvent(messageId), IntegrationEvent.JsonOptions));
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(e, db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<Message> MessageAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private async Task<List<string>> FailureNotesAsync(Seeded s)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await db.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body!).ToListAsync();
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Claim_moves_queued_to_sending_and_commits()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms();
        var sender = Sender(sms);

        SendClaim? claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            claim = await sender.ClaimAsync(db, s.MessageId, Ct);
            Assert.Null(db.Database.CurrentTransaction);
        }

        Assert.NotNull(claim);
        Assert.Equal((s.MessageId, 1, ContactChannel.Sms, s.Phone, "On my way"), (claim.MessageId, claim.Attempt, claim.Channel, claim.To, claim.Body));
        Assert.DoesNotContain(s.Phone, claim.ToString(), StringComparison.Ordinal);

        // Seen from another context: committed.
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal(DeliveryStatus.Sending, message.DeliveryStatus);
        Assert.Equal(1, message.SendAttempt);
        Assert.Equal(Noon, message.SendingStartedAt);
        Assert.Equal(Noon.AddMinutes(5), message.SendLeaseUntil);
        Assert.Equal(32, message.BodyHash?.Length);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes("On my way")), message.BodyHash);
        Assert.Equal(0, sms.Calls);

        // Only Queued is claimed.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Null(await sender.ClaimAsync(db, s.MessageId, Ct));

        // The claim runs in its own transaction: refused on a context that already has one.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.ClaimAsync(db, s.MessageId, Ct));
        }

        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim, Ct));
        message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        Assert.StartsWith("sms-", message.ProviderMessageId, StringComparison.Ordinal);
        Assert.Equal(1, sms.Calls);
    }

    [Fact]
    public async Task Commit_failure_after_provider_does_not_resend()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms();
        var service = Service(new OutcomeFailsOnce(sms));

        await Assert.ThrowsAsync<InvalidOperationException>(() => HandleQueuedAsync(s.TenantId, s.MessageId, service));
        Assert.Equal(1, sms.Calls);
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);

        // The host rolled back and redelivers the consumer message: the claim finds it Sending and skips it.
        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        Assert.Equal(1, sms.Calls);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sending, 1, (string?)null), (message.DeliveryStatus, message.SendAttempt, message.ProviderMessageId));
    }

    [Fact]
    public async Task Transient_failure_requeues_with_attempt_kept()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.Transient, "test-503"));
        var service = Service(Sender(sms));

        var thrown = await Assert.ThrowsAsync<ProviderSendException>(() => HandleQueuedAsync(s.TenantId, s.MessageId, service));
        Assert.Equal((ProviderFailureKind.Transient, "test-503"), (thrown.Kind, thrown.Code));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        Assert.Empty(await FailureNotesAsync(s));

        // The consumer's retry claims it again (attempt 2) and sends.
        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 2), (message.DeliveryStatus, message.SendAttempt));
        Assert.Equal(2, sms.Calls);
    }

    [Fact]
    public async Task Unclassified_provider_exception_is_transient()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms(_ => throw new HttpRequestException("provider down"));

        await Assert.ThrowsAsync<HttpRequestException>(() => HandleQueuedAsync(s.TenantId, s.MessageId, Service(Sender(sms))));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1), (message.DeliveryStatus, message.SendAttempt));
    }

    [Fact]
    public async Task Permanent_failure_fails_with_code()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.Permanent, "test-invalid-number"));
        var service = Service(Sender(sms));

        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        var note = Assert.Single(await FailureNotesAsync(s));
        Assert.Contains("test-invalid-number", note, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Phone, note, StringComparison.Ordinal);

        // Never retried: a redelivery skips it.
        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        Assert.Equal(1, sms.Calls);
    }

    [Fact]
    public async Task OptedOut_failure_records_provider_optout()
    {
        var s = await SeedAsync();
        var stopper = new RecordingStopper();
        var sms = new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.OptedOut, "twilio-21610"));

        await HandleQueuedAsync(s.TenantId, s.MessageId, Service(Sender(sms, stopper)));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Contains("twilio-21610", Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);

        await using var db = TenantScope.Create(Sql, s.TenantId);
        var optOut = await db.Set<ContactConsent>().AsNoTracking()
            .SingleAsync(c => c.Channel == ContactChannel.Sms && c.ContactPoint == s.Phone && c.Status == ConsentStatus.OptOut);
        Assert.Equal((MessageSender.ProviderOptOutSource, (Guid?)s.CustomerId), (optOut.Source, optOut.CustomerId));
        // The staff opt-out path: automated cadence steps stop for the customer.
        Assert.Equal([(s.CustomerId, EnrollmentStopReasons.OptedOut, true)], stopper.Stops);
    }

    [Fact]
    public async Task Stale_outcome_for_old_attempt_is_ignored()
    {
        var s = await SeedAsync();
        var sender = Sender(new ScriptedSms());
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(1, (await sender.ClaimAsync(db, s.MessageId, Ct))!.Attempt);

        // An outcome for an attempt that is not the current one changes nothing.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Skipped, await sender.RecordOutcomeAsync(db, s.MessageId, 2, new ProviderSendResult("future"), null, Ct));
        Assert.Equal((DeliveryStatus.Sending, (string?)null), await StatusAsync());

        // The message is settled back to Queued (as the reaper may do) and claimed again: attempt 1's late outcome is stale.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await db.Set<Message>().Where(m => m.Id == s.MessageId).ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryStatus, DeliveryStatus.Queued));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(2, (await sender.ClaimAsync(db, s.MessageId, Ct))!.Attempt);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Skipped, await sender.RecordOutcomeAsync(db, s.MessageId, 1, new ProviderSendResult("late"), null, Ct));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Skipped, await sender.RecordOutcomeAsync(db, s.MessageId, 1, null,
                new ProviderSendException(ProviderFailureKind.Permanent, "late"), Ct));
        Assert.Equal((DeliveryStatus.Sending, (string?)null), await StatusAsync());

        // The current attempt's outcome applies; after that nothing does.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Sent, await sender.RecordOutcomeAsync(db, s.MessageId, 2, new ProviderSendResult("current"), null, Ct));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Skipped, await sender.RecordOutcomeAsync(db, s.MessageId, 2, null,
                new ProviderSendException(ProviderFailureKind.Permanent, "again"), Ct));
        Assert.Equal((DeliveryStatus.Sent, "current"), await StatusAsync());
        Assert.Empty(await FailureNotesAsync(s));

        async Task<(DeliveryStatus, string?)> StatusAsync()
        {
            var message = await MessageAsync(s.TenantId, s.MessageId);
            return (message.DeliveryStatus, message.ProviderMessageId);
        }
    }
}
