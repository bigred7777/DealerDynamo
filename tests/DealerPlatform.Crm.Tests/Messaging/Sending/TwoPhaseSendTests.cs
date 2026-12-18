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
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
        public DateTime Now { get; set; } = utc;

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    /// <summary>Counts calls; each call runs the next scripted step (none left: accepted).</summary>
    private sealed class ScriptedSms(params Func<OutboundSms, Task>[] steps) : ISmsProvider
    {
        private int _calls;

        public int Calls => _calls;

        /// <summary>Whether any call was given a token that can be cancelled (M1: the provider call never takes the host's token).</summary>
        public bool SawCancellableToken { get; private set; }

        public async Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            SawCancellableToken |= ct.CanBeCanceled;
            var call = Interlocked.Increment(ref _calls);
            if (call <= steps.Length)
                await steps[call - 1](sms);
            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"));
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) => throw new InvalidOperationException("No email expected.");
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
        new FakeSettings(), CrmTestData.Resolver(new FakeSettings(), new FixedTime(Noon), sms, new NoEmail()),
        new RevocationService(new CustomerService(new FixedTime(Noon)), new FakeSettings(), new NoOpEnrollmentStopper(), new FixedTime(Noon),
            NullLogger<RevocationService>.Instance),
        CrmTestData.Usage(new FakeSettings()), CrmTestData.Allowance(new FakeSettings()), new SendOptions(), new FixedTime(Noon), NullLogger<MessageSender>.Instance)
    {
        private int _calls;

        public override Task<SendOutcome> RecordOutcomeAsync(
            PlatformDbContext db, Guid messageId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("Commit failed.")
                : base.RecordOutcomeAsync(db, messageId, attempt, result, failure, ct);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(Guid TenantId, Guid RooftopId, Guid CustomerId, string Phone, Guid MessageId, Guid? LeadId);

    /// <summary>
    /// A tenant, a customer with a written SMS opt-in and one Queued SMS to them (<paramref name="purpose"/>). With
    /// <paramref name="withLead"/>: a New lead with its first-response SLA job, which the message answers (<c>LeadId</c>).
    /// </summary>
    private async Task<Seeded> SeedAsync(MessagePurpose purpose = MessagePurpose.Conversational, bool withLead = false)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Send");
        // Plan 4 Task 6: the gate is open (entitled, live) and rooftop A has a crm number, the Logging provider's sender.
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        var sender = "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", sender, "crm");
        // A fictional (+1 555) number: the time-zone mapper answers Etc/Unknown, so only the rooftop's zone counts.
        var phone = "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = Noon.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
        });
        Guid? leadId = null;
        if (withLead)
        {
            var source = new LeadSource { TenantId = tenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
            db.Add(source);
            await db.SaveChangesAsync();
            var lead = new Lead
            {
                TenantId = tenantId, RooftopId = a, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
                ReceivedAt = Noon.AddMinutes(-20),
            };
            db.Add(lead);
            leadId = lead.Id;
        }

        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, a, null, Noon.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = phone,
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1), Purpose = purpose, LeadId = leadId,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        if (leadId is { } id)
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, id, Noon.AddMinutes(10), Ct);
        return new Seeded(tenantId, a, customerId, phone, message.Id, leadId);
    }

    private Task<DateTime?> FirstResponseAsync(Seeded s) => FirstResponseAsync(s, s.LeadId!.Value);

    private async Task<DateTime?> FirstResponseAsync(Seeded s, Guid leadId)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await db.Set<Lead>().AsNoTracking().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync();
    }

    private Task<bool> SlaJobPresentAsync(Seeded s) => SlaJobPresentAsync(s, s.LeadId!.Value);

    /// <summary>Whether the lead's first-response SLA job is still scheduled (dp_app cannot read platform.ScheduledJob: admin connection).</summary>
    private async Task<bool> SlaJobPresentAsync(Seeded s, Guid leadId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT 1 FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", s.TenantId), ("@k", CrmEvents.FirstResponseDueJob), ("@r", leadId))).Count > 0;

    /// <summary>Another New lead of the seeded customer at its rooftop, received at <paramref name="receivedAt"/>, with its SLA job.</summary>
    private async Task<Guid> SeedLeadAsync(Seeded s, DateTime receivedAt)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var source = new LeadSource { TenantId = s.TenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
        db.Add(source);
        await db.SaveChangesAsync();
        var lead = new Lead
        {
            TenantId = s.TenantId, RooftopId = s.RooftopId, CustomerId = s.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales,
            Status = LeadStatus.New, ReceivedAt = receivedAt,
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, lead.Id, receivedAt.AddMinutes(30), Ct);
        return lead.Id;
    }

    private static MessageSender Sender(ISmsProvider sms, RecordingStopper? stopper = null, TimeProvider? time = null) =>
        CrmTestData.Sender(new FakeSettings(), time ?? new FixedTime(Noon), sms, new NoEmail(), stopper: stopper);

    private static MessageService Service(MessageSender sender) =>
        new(new FakeSettings(), sender, CrmTestData.Tokens(), CrmTestData.NoPeople, new FixedTime(Noon), NullLogger<MessageService>.Instance);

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

    /// <summary>Runs <c>crm.message.send</c> as SchedulerHost does: one transaction on the host's context, handler, save, commit.</summary>
    private async Task RunSendJobAsync(Guid tenantId, Guid messageId, MessageService service)
    {
        var handler = new MessageSendJobHandler(service);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.MessageSendJob, messageId, 1, Guid.NewGuid()), db, Ct);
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

        // M1: the provider call does not take the caller's token (a scheduler run budget must not cut a send short).
        using var live = new CancellationTokenSource();
        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim, live.Token));
        message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        Assert.StartsWith("sms-", message.ProviderMessageId, StringComparison.Ordinal);
        Assert.Equal(1, sms.Calls);
        Assert.False(sms.SawCancellableToken);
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

    /// <summary>Unclassified exceptions that certainly happened before the request left (or are not about the request) are Transient.</summary>
    [Theory]
    [InlineData("invalid-operation")]
    [InlineData("connection-error")]
    [InlineData("name-resolution")]
    public async Task Unclassified_provider_exception_is_transient(string kind)
    {
        var s = await SeedAsync();
        Exception error = kind switch
        {
            "invalid-operation" => new InvalidOperationException("bug"),
            "connection-error" => new HttpRequestException(HttpRequestError.ConnectionError, "refused"),
            _ => new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
        };
        var sms = new ScriptedSms(_ => throw error);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => HandleQueuedAsync(s.TenantId, s.MessageId, Service(Sender(sms))));
        Assert.Same(error, thrown);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1), (message.DeliveryStatus, message.SendAttempt));
    }

    /// <summary>
    /// I1 (R3): an outcome that cannot be known (a timeout, a cancellation that is not the host's, a failure after the request may have
    /// been sent, or an adapter's Unknown) leaves the message Sending with its lease and records nothing; a redelivery never resends it.
    /// </summary>
    [Theory]
    [InlineData("task-cancelled")]
    [InlineData("operation-cancelled")]
    [InlineData("timeout")]
    [InlineData("response-ended")]
    [InlineData("http-unknown")]
    [InlineData("io")]
    [InlineData("http-io")]
    [InlineData("provider-unknown")]
    public async Task Unknown_outcome_stays_sending_and_is_never_resent(string kind)
    {
        var s = await SeedAsync(withLead: true);
        Exception error = kind switch
        {
            "task-cancelled" => new TaskCanceledException("HttpClient.Timeout elapsed"),
            "operation-cancelled" => new OperationCanceledException(new CancellationToken(canceled: true)),
            "timeout" => new TimeoutException(),
            "response-ended" => new HttpRequestException(HttpRequestError.ResponseEnded, "ended"),
            "http-unknown" => new HttpRequestException("provider down"),
            "io" => new IOException("connection reset while reading the response"),
            "http-io" => new HttpIOException(HttpRequestError.ResponseEnded),
            _ => new ProviderSendException(ProviderFailureKind.Unknown, "test-unknown"),
        };
        var sms = new ScriptedSms(_ => throw error);
        var service = Service(Sender(sms));

        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sending, 1, Noon.AddMinutes(5), (string?)null),
            (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil, message.ProviderMessageId));
        Assert.Empty(await FailureNotesAsync(s));
        Assert.Null(await FirstResponseAsync(s));
        Assert.True(await SlaJobPresentAsync(s));

        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        await RunSendJobAsync(s.TenantId, s.MessageId, service);
        Assert.Equal(1, sms.Calls);
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
    }

    /// <summary>I2 (R3): the first response (and the SLA-job cancel) is recorded only by the Sent outcome, at the claim's time, once.</summary>
    [Fact]
    public async Task First_response_is_recorded_only_when_sent()
    {
        // A permanent failure: never a response.
        var failed = await SeedAsync(withLead: true);
        await HandleQueuedAsync(failed.TenantId, failed.MessageId,
            Service(Sender(new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.Permanent, "test-landline")))));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(failed.TenantId, failed.MessageId)).DeliveryStatus);
        Assert.Null(await FirstResponseAsync(failed));
        Assert.True(await SlaJobPresentAsync(failed));

        // A transient failure, then a retry that is sent. The provider moves the clock on, so the outcome's time differs from the claim's.
        var s = await SeedAsync(withLead: true);
        var clock = new FixedTime(Noon);
        var sms = new ScriptedSms(
            _ => throw new ProviderSendException(ProviderFailureKind.Transient, "test-503"),
            _ => { clock.Now = Noon.AddMinutes(2); return Task.CompletedTask; });
        var service = Service(Sender(sms, time: clock));
        await Assert.ThrowsAsync<ProviderSendException>(() => HandleQueuedAsync(s.TenantId, s.MessageId, service));
        Assert.Null(await FirstResponseAsync(s));
        Assert.True(await SlaJobPresentAsync(s));

        clock.Now = Noon.AddMinutes(1);
        await HandleQueuedAsync(s.TenantId, s.MessageId, service);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 2, Noon.AddMinutes(2)), (message.DeliveryStatus, message.SendAttempt, message.SentAt));
        Assert.Equal(Noon.AddMinutes(1), await FirstResponseAsync(s));
        Assert.False(await SlaJobPresentAsync(s));
    }

    /// <summary>
    /// Fix round 2 (N1): without a <c>LeadId</c> the Sent outcome answers only the open leads that were already there at the claim (the
    /// first response is stamped with the claim's time): a lead received between the claim and the outcome keeps its SLA job.
    /// </summary>
    [Fact]
    public async Task Sent_outcome_answers_only_leads_received_by_the_claim()
    {
        var s = await SeedAsync();
        var early = await SeedLeadAsync(s, Noon.AddMinutes(-20));
        var sender = Sender(new ScriptedSms());
        SendClaim claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = (await sender.ClaimAsync(db, s.MessageId, Ct))!;
        var late = await SeedLeadAsync(s, Noon.AddMinutes(1));

        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim, Ct));
        Assert.Equal(Noon, await FirstResponseAsync(s, early));
        Assert.False(await SlaJobPresentAsync(s, early));
        Assert.Null(await FirstResponseAsync(s, late));
        Assert.True(await SlaJobPresentAsync(s, late));
    }

    /// <summary>Fix round 2 (N3): MarkSentAsync needs the caller's open transaction and a message that is Sending.</summary>
    [Fact]
    public async Task Mark_sent_requires_a_transaction_and_a_sending_message()
    {
        var s = await SeedAsync();
        var sender = Sender(new ScriptedSms());

        // Queued (not claimed), inside a transaction: refused.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var queued = await db.Set<Message>().SingleAsync(m => m.Id == s.MessageId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.MarkSentAsync(db, queued, "p1", Noon, ct: Ct));
        }

        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.NotNull(await sender.ClaimAsync(db, s.MessageId, Ct));

        // Sending, but no transaction open: refused.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var sending = await db.Set<Message>().SingleAsync(m => m.Id == s.MessageId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.MarkSentAsync(db, sending, "p1", Noon, ct: Ct));
        }

        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
    }

    /// <summary>
    /// Fix round 2 (N4): the sent time is the provider's timestamp when given, else the claim's time, never the settle time (for the
    /// reaper); the normal outcome path stamps the outcome time.
    /// </summary>
    [Fact]
    public async Task Mark_sent_takes_the_send_time_from_the_provider_or_the_claim()
    {
        var s = await SeedAsync();
        var sender = Sender(new ScriptedSms());
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.NotNull(await sender.ClaimAsync(db, s.MessageId, Ct));
        var settle = Noon.AddMinutes(30);

        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var message = await db.Set<Message>().SingleAsync(m => m.Id == s.MessageId);
            await sender.MarkSentAsync(db, message, "p1", settle, ct: Ct);
            Assert.Equal((DeliveryStatus.Sent, Noon), (message.DeliveryStatus, message.SentAt)); // SendingStartedAt
            await tx.RollbackAsync();
        }

        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var message = await db.Set<Message>().SingleAsync(m => m.Id == s.MessageId);
            await sender.MarkSentAsync(db, message, "p1", settle, Noon.AddMinutes(3), ct: Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var sent = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, Noon.AddMinutes(3), "p1"), (sent.DeliveryStatus, sent.SentAt, sent.ProviderMessageId));
    }

    /// <summary>M2: cancelled after the claim committed but before the provider call → back to Queued (never stuck Sending).</summary>
    [Fact]
    public async Task Cancellation_after_claim_requeues()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms();
        var sender = Sender(sms);
        SendClaim claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = (await sender.ClaimAsync(db, s.MessageId, Ct))!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendClaimedAsync(claim, new CancellationToken(canceled: true)));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        Assert.Equal(0, sms.Calls);
    }

    /// <summary>Final fix wave (F4): too little of the lease left to call the provider → Transient pre-send failure, Queued again, no call.</summary>
    [Fact]
    public async Task Lease_too_short_before_the_call_requeues_without_calling_the_provider()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms();
        var time = new FixedTime(Noon);
        var sender = Sender(sms, time: time);
        SendClaim claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = (await sender.ClaimAsync(db, s.MessageId, Ct))!;

        time.Now = claim.LeaseUntil - MessageSender.PreSendLeaseMargin + TimeSpan.FromSeconds(1);
        var thrown = await Assert.ThrowsAsync<ProviderSendException>(() => sender.SendClaimedAsync(claim, Ct));
        Assert.Equal((ProviderFailureKind.Transient, MessageSender.LeaseExpiredBeforeSendCode), (thrown.Kind, thrown.Code));
        Assert.Equal(0, sms.Calls);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));

        // With the margin left, the call goes ahead.
        time.Now = Noon;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = (await sender.ClaimAsync(db, s.MessageId, Ct))!;
        time.Now = claim.LeaseUntil - MessageSender.PreSendLeaseMargin - TimeSpan.FromSeconds(1);
        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim, Ct));
        Assert.Equal(1, sms.Calls);
    }

    /// <summary>Final fix wave (T2): a pre-send failure spent no provider call and does not exhaust the attempts; a provider's Transient does.</summary>
    [Fact]
    public async Task Pre_send_failures_do_not_count_towards_max_attempts()
    {
        var s = await SeedAsync();
        var sender = Sender(new ScriptedSms());
        var max = new SendOptions().MaxAttempts;
        foreach (var code in new[] { "twilio-secret-unavailable", "sendgrid-secret-unavailable", "twilio-no-route-key", "twilio-route-key-unreadable",
                     MessageSender.CancelledBeforeSendCode, MessageSender.LeaseExpiredBeforeSendCode })
        {
            Assert.True(MessageSender.IsPreSendCode(code), code);
            await using (var db = TenantScope.Create(Sql, s.TenantId))
                await sender.ClaimAsync(db, s.MessageId, Ct);
            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId))
                await Db.ExecAsync(admin, "UPDATE crm.Message SET SendAttempt = @a WHERE Id = @m", ("@a", max), ("@m", s.MessageId));
            await using (var db = TenantScope.Create(Sql, s.TenantId))
                Assert.Equal(SendOutcome.Requeued, await sender.RecordOutcomeAsync(db, s.MessageId, max, null,
                    new ProviderSendException(ProviderFailureKind.Transient, code), Ct));
        }
        Assert.False(MessageSender.IsPreSendCode("twilio-http-503"));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await sender.ClaimAsync(db, s.MessageId, Ct);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId))
            await Db.ExecAsync(admin, "UPDATE crm.Message SET SendAttempt = @a WHERE Id = @m", ("@a", max), ("@m", s.MessageId));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Failed, await sender.RecordOutcomeAsync(db, s.MessageId, max, null,
                new ProviderSendException(ProviderFailureKind.Transient, "twilio-http-503"), Ct));
    }

    /// <summary>Final fix wave (F4): the lease and the lookup grace are at least a minute each.</summary>
    [Fact]
    public void Send_options_need_a_minute_of_lease_and_grace()
    {
        static SendOptions From(string key, string value) =>
            SendOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build());
        Assert.Throws<InvalidOperationException>(() => From(SendOptions.LeaseDurationKey, "00:00:59"));
        Assert.Throws<InvalidOperationException>(() => From(SendOptions.LookupGraceKey, "00:00:30"));
        Assert.Equal(TimeSpan.FromMinutes(1), From(SendOptions.LeaseDurationKey, "00:01:00").LeaseDuration);
        Assert.Equal(TimeSpan.FromMinutes(1), From(SendOptions.LookupGraceKey, "00:01:00").LookupGrace);
    }

    [Fact]
    public async Task Expired_failure_fails_with_quiet_hours_reason()
    {
        var s = await SeedAsync();
        var sms = new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.Expired, "twilio-30036"));

        await HandleQueuedAsync(s.TenantId, s.MessageId, Service(Sender(sms)));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Contains("not sent: expired-quiet-hours.", Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);
    }

    /// <summary>The scheduler path (<c>crm.message.send</c>): a transient failure requeues and propagates (the job is retried), then sends.</summary>
    [Fact]
    public async Task Transient_failure_on_the_send_job_requeues()
    {
        var s = await SeedAsync(MessagePurpose.Automated);
        var sms = new ScriptedSms(_ => throw new ProviderSendException(ProviderFailureKind.Transient, "test-429"));
        var service = Service(Sender(sms));

        await Assert.ThrowsAsync<ProviderSendException>(() => RunSendJobAsync(s.TenantId, s.MessageId, service));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1), (message.DeliveryStatus, message.SendAttempt));

        await RunSendJobAsync(s.TenantId, s.MessageId, service);
        message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 2), (message.DeliveryStatus, message.SendAttempt));
        Assert.Equal(2, sms.Calls);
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
        Guid flagId;
        await using (var flagDb = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await flagDb.Database.BeginTransactionAsync();
            var revocations = new RevocationService(new CustomerService(new FixedTime(Noon)), new FakeSettings(), new NoOpEnrollmentStopper(),
                new FixedTime(Noon), NullLogger<RevocationService>.Instance);
            flagId = (await revocations.FlagAsync(flagDb, ContactChannel.Sms, s.Phone, s.CustomerId, s.MessageId, s.RooftopId,
                PossibleRevocationTrigger.Phrase, Noon.AddMinutes(-5), Ct))!.Value;
            await flagDb.SaveChangesAsync();
            await tx.CommitAsync();
        }

        await HandleQueuedAsync(s.TenantId, s.MessageId, Service(Sender(sms, stopper)));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Contains("twilio-21610", Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);

        await using var db = TenantScope.Create(Sql, s.TenantId);
        var optOut = await db.Set<ContactConsent>().AsNoTracking()
            .SingleAsync(c => c.Channel == ContactChannel.Sms && c.ContactPoint == s.Phone && c.Status == ConsentStatus.OptOut);
        Assert.Equal((MessageSender.ProviderOptOutSource, (Guid?)s.CustomerId, ConsentBasis.InboundInitiated, $"twilio-21610;message:{s.MessageId}"),
            (optOut.Source, optOut.CustomerId, optOut.Basis, optOut.EvidenceRef));
        var flag = await db.Set<PossibleRevocation>().AsNoTracking().SingleAsync(r => r.Id == flagId);
        Assert.Equal(PossibleRevocationStatus.Confirmed, flag.Status);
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
