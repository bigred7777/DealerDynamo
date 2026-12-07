using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 4 Task 2: the send reaper (<c>crm.message.reap</c>) and two-phase system texts.</summary>
[Collection("platform")]
public sealed class ReaperTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>12:00 EDT: inside the default 08:00-21:00 window.</summary>
    private static readonly DateTime Noon = new(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);

    /// <summary>The claim's lease (default 5 min) and the lookup grace (default 10 min).</summary>
    private static readonly DateTime LeaseEnd = Noon.AddMinutes(5);

    private static readonly DateTime GraceEnd = LeaseEnd.AddMinutes(10);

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

    /// <summary>An SMS provider whose sends run <see cref="OnSend"/> and whose lookups answer <see cref="Lookup"/>.</summary>
    private sealed class FakeSms : ISmsProvider
    {
        private int _sends;
        private int _lookups;

        public Func<OutboundSms, Task> OnSend { get; set; } = _ => Task.CompletedTask;

        public Func<SendLookup, SendLookupResult> Lookup { get; set; } = _ => new SendLookupResult.Unknown();

        public int Sends => _sends;

        public int Lookups => _lookups;

        public List<SendLookup> Asked { get; } = [];

        public async Task<ProviderSendResult> SendAsync(OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref _sends);
            await OnSend(sms);
            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"));
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
        {
            Interlocked.Increment(ref _lookups);
            lock (Asked) Asked.Add(lookup);
            return Task.FromResult(Lookup(lookup));
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(OutboundEmail email, CancellationToken ct) => throw new InvalidOperationException("No email expected.");

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            throw new InvalidOperationException("No email lookup expected.");
    }

    /// <summary>A system-text sender whose first outcome fails to commit (thrown before its transaction does anything).</summary>
    private sealed class SystemOutcomeFailsOnce(ISmsProvider sms, TimeProvider time) : SystemSmsSender(
        sms, Revocations(time), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance)
    {
        private int _calls;

        public override Task<SendOutcome> RecordOutcomeAsync(
            PlatformDbContext db, Guid requestId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("Commit failed.")
                : base.RecordOutcomeAsync(db, requestId, attempt, result, failure, ct);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(Guid TenantId, Guid RooftopId, Guid CustomerId, string Phone, Guid MessageId, Guid? LeadId);

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private static RevocationService Revocations(TimeProvider time) =>
        new(new CustomerService(time), new FakeSettings(), new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance);

    /// <summary>A tenant, a customer with a written SMS opt-in and one Queued conversational SMS; with <paramref name="withLead"/>, a New lead it answers.</summary>
    private async Task<Seeded> SeedAsync(bool withLead = false)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Reap");
        var phone = FictionalPhone();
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
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = "+15550000000", ToAddress = phone,
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1), Purpose = MessagePurpose.Conversational,
            LeadId = leadId,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, customerId, phone, message.Id, leadId);
    }

    private static MessageSender Sender(ISmsProvider sms, TimeProvider time) => CrmTestData.Sender(new FakeSettings(), time, sms, new NoEmail());

    /// <summary>Claims the seeded message at <see cref="Noon"/> and leaves it Sending (the provider call's outcome never recorded).</summary>
    private async Task ClaimAsync(Seeded s, FakeSms sms)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        Assert.NotNull(await Sender(sms, new FixedTime(Noon)).ClaimAsync(db, s.MessageId, Ct));
    }

    private static SendReaperJobHandler Reaper(FakeSms sms, TimeProvider time, SystemSmsSender? systemTexts = null) =>
        new(Sender(sms, time), systemTexts ?? new SystemSmsSender(sms, Revocations(time), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance),
            sms, new NoEmail(), new SendOptions(), time, NullLogger<SendReaperJobHandler>.Instance);

    /// <summary>Runs <c>crm.message.reap</c> as SchedulerHost does: one transaction on the host's context, handler, save, commit.</summary>
    private async Task ReapAsync(Guid tenantId, Guid refId, SendReaperJobHandler handler)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.MessageReapJob, refId, 1, Guid.NewGuid()), db, Ct);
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

    /// <summary>The due time of a job, or null when there is none (dp_app cannot read platform.ScheduledJob: admin connection).</summary>
    private async Task<DateTime?> JobDueAsync(Guid tenantId, string kind, Guid refId)
    {
        var rows = await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
            ("@t", tenantId), ("@k", kind), ("@r", refId));
        return rows.Count == 0 ? null : (DateTime)rows[0][0]!;
    }

    // ---------------------------------------------------------------- reaper: messages

    [Fact]
    public async Task Reaper_found_marks_sent()
    {
        var s = await SeedAsync(withLead: true);
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.Found("SMfound1") };
        await ClaimAsync(s, sms);

        // The claim scheduled the reaper for the message's tenant at the end of its lease.
        Assert.Equal(LeaseEnd, await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));

        // Before the lease ends the reaper does not ask the provider; it waits for the lease.
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(Noon.AddMinutes(2))));
        Assert.Equal(0, sms.Lookups);
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(1))));

        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, "SMfound1", (DateTime?)Noon, (DateTime?)null),
            (message.DeliveryStatus, message.ProviderMessageId, message.SentAt, message.SendLeaseUntil));
        // Settled through MarkSentAsync: the lead's first response is the claim's time.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(Noon, await db.Set<Lead>().Where(l => l.Id == s.LeadId).Select(l => l.FirstResponseAt).SingleAsync());

        // The lookup window: from a minute before the claim to the lease end plus the grace; matched on the stored body hash.
        var asked = Assert.Single(sms.Asked);
        Assert.Equal((s.MessageId, "+15550000000", s.Phone, Noon.AddMinutes(-1), GraceEnd),
            (asked.MessageId, asked.From, asked.To, asked.SentAfterUtc, asked.SentBeforeUtc));
        Assert.Equal(message.BodyHash, asked.BodyHash);
        Assert.Empty(await FailureNotesAsync(s));
    }

    [Fact]
    public async Task Reaper_not_found_after_grace_requeues()
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.NotFound() };
        await ClaimAsync(s, sms);

        // NotFound within the grace: wait, and look again in a minute.
        var within = LeaseEnd.AddMinutes(1);
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(within)));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Equal(within.AddMinutes(1), await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));

        // NotFound once the grace has passed: Queued (resend allowed), and the send job is due now.
        var after = GraceEnd.AddSeconds(1);
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(after)));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Queued, 1, (DateTime?)null, (DateTime?)null, (string?)null),
            (message.DeliveryStatus, message.SendAttempt, message.SendingStartedAt, message.SendLeaseUntil, message.ProviderMessageId));
        Assert.Equal(after, await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));
        Assert.Equal(0, sms.Sends);
        Assert.Empty(await FailureNotesAsync(s));

        // The send job's claim takes the next attempt.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var sender = Sender(sms, new FixedTime(after));
            Assert.Equal(SendOutcome.Sent, await sender.SendAsync(db, s.MessageId, Ct));
        }

        message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, 2), (message.DeliveryStatus, message.SendAttempt));
        Assert.Equal(1, sms.Sends);
    }

    [Fact]
    public async Task Reaper_unknown_after_grace_fails_with_note()
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.Unknown() };
        await ClaimAsync(s, sms);

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(3))));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Empty(await FailureNotesAsync(s));

        // A lookup that throws is unknown too: still waiting within the grace.
        sms.Lookup = _ => throw new HttpRequestException("boom");
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(6))));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);

        sms.Lookup = _ => new SendLookupResult.Unknown();
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddSeconds(1))));
        // A second run (the job ran twice after a lease expiry) changes nothing.
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddMinutes(2))));

        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, (DateTime?)null, (string?)null), (message.DeliveryStatus, message.SendLeaseUntil, message.ProviderMessageId));
        var note = Assert.Single(await FailureNotesAsync(s));
        Assert.Contains(MessageSender.UnknownOutcomeReason, note, StringComparison.Ordinal);
        Assert.Equal("send-outcome-unknown", MessageSender.UnknownOutcomeReason);
        Assert.Equal(0, sms.Sends);
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));
    }

    [Fact]
    public async Task Reaper_ignores_message_settled_by_callback()
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => throw new InvalidOperationException("No lookup expected.") };
        await ClaimAsync(s, sms);

        // A status callback settled it (Task 9 applies callbacks; here the row is set as one would).
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var message = await db.Set<Message>().SingleAsync(m => m.Id == s.MessageId);
            message.DeliveryStatus = DeliveryStatus.Delivered;
            message.ProviderMessageId = "SMcallback1";
            await db.SaveChangesAsync();
        }

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddMinutes(1))));

        var after = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, "SMcallback1"), (after.DeliveryStatus, after.ProviderMessageId));
        Assert.Equal(0, sms.Lookups);
        Assert.Empty(await FailureNotesAsync(s));
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));

        // A job for an id that is neither a message nor a system text is dropped.
        await ReapAsync(s.TenantId, Guid.NewGuid(), Reaper(sms, new FixedTime(GraceEnd.AddMinutes(1))));
    }

    // ---------------------------------------------------------------- system texts

    private sealed record SystemSeeded(Guid TenantId, Guid RooftopId, string OurNumber, string Phone, Guid ConsentId);

    /// <summary>A tenant whose rooftop has a crm SMS number and a phone that just opted out (no customer).</summary>
    private async Task<SystemSeeded> SeedOptOutAsync()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "ReapSys");
        var ours = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", ours, "crm");
        var phone = FictionalPhone();
        await using var db = TenantScope.Create(Sql, tenantId);
        var optOut = new ContactConsent
        {
            TenantId = tenantId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptOut, Source = "sms-keyword",
            CapturedAt = Noon.AddMinutes(-1), Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:SMstop1",
        };
        db.Add(optOut);
        await db.SaveChangesAsync();
        return new SystemSeeded(tenantId, a, ours, phone, optOut.Id);
    }

    /// <summary>Delivers <c>crm.sms.system_reply</c> as ConsumerHost does: one transaction on the host's context, handler, save, commit.</summary>
    private async Task HandleSystemSmsAsync(SystemSeeded s, Guid requestId, SystemSmsSender sender)
    {
        var handler = new SystemSmsHandler(sender, NullLogger<SystemSmsHandler>.Instance);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.SystemSmsRequested, CrmEvents.SystemSmsRequested, s.TenantId, s.RooftopId, Guid.NewGuid(),
            DateTime.UtcNow, JsonSerializer.SerializeToElement(
                new SystemSmsRequestedEvent(requestId, SystemSmsKinds.OptOutConfirmation, s.RooftopId, ConsentId: s.ConsentId), IntegrationEvent.JsonOptions));
        await using var db = TenantScope.Create(Sql, s.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(e, db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<SystemSmsRequest> SystemRequestAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<SystemSmsRequest>().AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task System_text_commit_failure_does_not_resend()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms();
        var time = new FixedTime(Noon);
        var sender = new SystemOutcomeFailsOnce(sms, time);
        var requestId = Guid.NewGuid();

        // The provider accepted the confirmation, then the outcome's commit failed: the host rolls back and will redeliver.
        await Assert.ThrowsAsync<InvalidOperationException>(() => HandleSystemSmsAsync(s, requestId, sender));
        Assert.Equal(1, sms.Sends);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((SystemSmsKinds.OptOutConfirmation, s.Phone, (Guid?)s.RooftopId), (row.Kind, row.To, row.RooftopId));
        Assert.Equal((1, (DateTime?)Noon, (DateTime?)LeaseEnd, (DateTime?)null, (string?)null),
            (row.SendAttempt, row.SendingStartedAt, row.SendLeaseUntil, row.SentAt, row.ProviderMessageId));
        Assert.Equal(LeaseEnd, await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, row.Id));

        // The redelivery finds the claim Sending: nothing is sent again.
        await HandleSystemSmsAsync(s, requestId, sender);
        Assert.Equal(1, sms.Sends);
        row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((1, (DateTime?)null, (DateTime?)null), (row.SendAttempt, row.SentAt, row.FailedAt));

        // The reaper: unknown within the grace waits; after the grace the text is failed (send-outcome-unknown), never resent.
        sms.Lookup = _ => new SendLookupResult.Unknown();
        await ReapAsync(s.TenantId, row.Id, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(1)), sender));
        Assert.Null((await SystemRequestAsync(s.TenantId)).FailedAt);
        var asked = Assert.Single(sms.Asked);
        Assert.Equal((row.Id, s.OurNumber, s.Phone, Noon.AddMinutes(-1), GraceEnd), (asked.MessageId, asked.From, asked.To, asked.SentAfterUtc, asked.SentBeforeUtc));
        Assert.Equal(32, asked.BodyHash.Length);

        sms.Lookup = _ => new SendLookupResult.NotFound();
        await ReapAsync(s.TenantId, row.Id, Reaper(sms, new FixedTime(GraceEnd.AddSeconds(1)), sender));
        row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(((DateTime?)GraceEnd.AddSeconds(1), MessageSender.UnknownOutcomeReason, (DateTime?)null, (DateTime?)null),
            (row.FailedAt, row.FailureReason, row.SentAt, row.SendLeaseUntil));
        Assert.Equal(1, sms.Sends);

        // Another redelivery still sends nothing.
        await HandleSystemSmsAsync(s, requestId, sender);
        Assert.Equal(1, sms.Sends);
    }

    [Fact]
    public async Task System_text_found_by_reaper_is_sent()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms { OnSend = _ => throw new TimeoutException() };
        var time = new FixedTime(Noon);
        var sender = new SystemSmsSender(sms, Revocations(time), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);

        // An unknown outcome records nothing and does not throw: the claim stays Sending for the reaper.
        await HandleSystemSmsAsync(s, Guid.NewGuid(), sender);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((1, (DateTime?)Noon, (DateTime?)null), (row.SendAttempt, row.SendingStartedAt, row.SentAt));

        sms.Lookup = _ => new SendLookupResult.Found("SMsys1");
        await ReapAsync(s.TenantId, row.Id, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(1)), sender));
        row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(((DateTime?)Noon, "SMsys1", (DateTime?)null, (DateTime?)null), (row.SentAt, row.ProviderMessageId, row.FailedAt, row.SendLeaseUntil));
        Assert.Equal(1, sms.Sends);
    }

    [Fact]
    public async Task System_text_is_sent_two_phase_and_once()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms();
        var time = new FixedTime(Noon);
        var sender = new SystemSmsSender(sms, Revocations(time), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);
        var requestId = Guid.NewGuid();

        // The provider is called with no transaction open on any context (the claim committed first).
        sms.OnSend = async sent =>
        {
            await using var other = TenantScope.Create(Sql, s.TenantId);
            var claimed = await other.Set<SystemSmsRequest>().AsNoTracking().SingleAsync();
            Assert.Equal((claimed.Id, 1, (DateTime?)Noon), (sent.MessageId, claimed.SendAttempt, claimed.SendingStartedAt));
        };
        await HandleSystemSmsAsync(s, requestId, sender);
        await HandleSystemSmsAsync(s, requestId, sender);

        Assert.Equal(1, sms.Sends);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(((DateTime?)Noon, (DateTime?)null), (row.SentAt, row.SendLeaseUntil));
        Assert.StartsWith("sms-", row.ProviderMessageId, StringComparison.Ordinal);
        // A settled outcome cancels the reaper's job.
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, row.Id));
    }

    // ---------------------------------------------------------------- logging providers

    [Fact]
    public async Task Logging_providers_answer_lookups_from_their_own_sends()
    {
        var sms = new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance);
        var email = new LoggingEmailProvider(NullLogger<LoggingEmailProvider>.Instance);
        var sent = Guid.NewGuid();
        var other = Guid.NewGuid();
        var accepted = await sms.SendAsync(new OutboundSms(sent, "+15550000000", "+15550000001", "Hi"), Ct);
        var mailed = await email.SendAsync(new OutboundEmail(other, "a@dealer.example", "b@customer.example", "S", "<p>x</p>"), Ct);

        SendLookup Ask(Guid id) => new(id, "f", "t", new byte[32], Noon, Noon.AddMinutes(15));
        Assert.Equal(new SendLookupResult.Found(accepted.ProviderMessageId), await sms.LookupAsync(ProviderConnectionContext.None, Ask(sent), Ct));
        Assert.Equal(new SendLookupResult.NotFound(), await sms.LookupAsync(ProviderConnectionContext.None, Ask(other), Ct));
        Assert.Equal(new SendLookupResult.Found(mailed.ProviderMessageId), await email.LookupAsync(ProviderConnectionContext.None, Ask(other), Ct));
        Assert.Equal(new SendLookupResult.NotFound(), await email.LookupAsync(ProviderConnectionContext.None, Ask(sent), Ct));
        Assert.DoesNotContain("+1555", Ask(sent).ToString(), StringComparison.Ordinal);
    }
}
