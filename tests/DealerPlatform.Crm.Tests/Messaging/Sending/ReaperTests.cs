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

        /// <summary>Runs while the lookup is in flight, before it answers (the row may change meanwhile).</summary>
        public Func<SendLookup, Task> DuringLookup { get; set; } = _ => Task.CompletedTask;

        public int Sends => _sends;

        public int Lookups => _lookups;

        public List<SendLookup> Asked { get; } = [];

        public async Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref _sends);
            await OnSend(sms);
            return new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"));
        }

        public async Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
        {
            Interlocked.Increment(ref _lookups);
            lock (Asked) Asked.Add(lookup);
            await DuringLookup(lookup);
            return Lookup(lookup);
        }
    }

    /// <summary>An email provider that accepts sends and answers lookups with <see cref="Lookup"/>.</summary>
    private sealed class FakeEmail : IEmailProvider
    {
        public Func<SendLookup, SendLookupResult> Lookup { get; set; } = _ => new SendLookupResult.Unknown();

        public int Lookups { get; private set; }

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            Task.FromResult(new ProviderSendResult("em-" + Guid.NewGuid().ToString("N")));

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult(Lookup(lookup));
        }
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) => throw new InvalidOperationException("No email expected.");

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            throw new InvalidOperationException("No email lookup expected.");
    }

    /// <summary>A system-text sender whose first outcome fails to commit (thrown before its transaction does anything).</summary>
    private sealed class SystemOutcomeFailsOnce(ISmsProvider sms, TimeProvider time) : SystemSmsSender(
        CrmTestData.Resolver(new FakeSettings(), time, sms, new NoEmail()), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance)
    {
        private int _calls;

        public override Task<SendOutcome> RecordOutcomeAsync(
            PlatformDbContext db, Guid requestId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("Commit failed.")
                : base.RecordOutcomeAsync(db, requestId, attempt, result, failure, ct);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(Guid TenantId, Guid RooftopId, Guid CustomerId, string Phone, Guid MessageId, Guid? LeadId, string Sender);

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private static RevocationService Revocations(TimeProvider time) =>
        new(new CustomerService(time), new FakeSettings(), new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance);

    /// <summary>A tenant, a customer with a written SMS opt-in and one Queued conversational SMS; with <paramref name="withLead"/>, a New lead it answers.</summary>
    private async Task<Seeded> SeedAsync(bool withLead = false, ContactChannel channel = ContactChannel.Sms, int priorAttempts = 0)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Reap");
        // Plan 4 Task 6: the gate is open (entitled, live) and rooftop A has a crm sender, the Logging provider's.
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        var sender = channel == ContactChannel.Email ? $"crm-{Guid.NewGuid():N}@dealer.example" : FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, channel == ContactChannel.Email ? "Email" : "Sms", sender, "crm");
        var email = channel == ContactChannel.Email ? $"pat{Guid.NewGuid():N}@customer.example" : null;
        var phone = email ?? FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", email is null ? [] : [email], email is null ? [phone] : []);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = channel, ContactPoint = phone, Status = ConsentStatus.OptIn,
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

        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, channel, a, null, Noon.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound,
            FromAddress = sender, ToAddress = phone, Subject = email is null ? null : "Hello",
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Noon.AddMinutes(-1), Purpose = MessagePurpose.Conversational,
            LeadId = leadId, SendAttempt = priorAttempts,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, customerId, phone, message.Id, leadId, sender);
    }

    private static MessageSender Sender(ISmsProvider sms, TimeProvider time, IEmailProvider? email = null) =>
        CrmTestData.Sender(new FakeSettings(), time, sms, email ?? new NoEmail());

    /// <summary>Claims the seeded message at <see cref="Noon"/> and leaves it Sending (the provider call's outcome never recorded).</summary>
    private async Task ClaimAsync(Seeded s, FakeSms sms, IEmailProvider? email = null)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        Assert.NotNull(await Sender(sms, new FixedTime(Noon), email).ClaimAsync(db, s.MessageId, Ct));
    }

    private static SendReaperJobHandler Reaper(FakeSms sms, TimeProvider time, SystemSmsSender? systemTexts = null, IEmailProvider? email = null) =>
        new(Sender(sms, time, email), systemTexts ?? new SystemSmsSender(CrmTestData.Resolver(new FakeSettings(), time, sms, new NoEmail()), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance),
            new MessagingProviderAdapters(sms, email ?? new NoEmail(), CrmTestData.NoAdapters),
            new SendOptions(), time, NullLogger<SendReaperJobHandler>.Instance);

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
        Assert.Equal((s.MessageId, s.Sender, s.Phone, Noon.AddMinutes(-5), GraceEnd), // T6: 5 minutes of clock slack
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
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a], ContactChannel.Sms);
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
    private Task HandleSystemSmsAsync(SystemSeeded s, Guid requestId, SystemSmsSender sender) =>
        HandleSystemSmsAsync(s, new SystemSmsRequestedEvent(requestId, SystemSmsKinds.OptOutConfirmation, s.RooftopId, ConsentId: s.ConsentId), sender);

    private async Task HandleSystemSmsAsync(SystemSeeded s, SystemSmsRequestedEvent request, SystemSmsSender sender)
    {
        var handler = new SystemSmsHandler(sender, NullLogger<SystemSmsHandler>.Instance);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.SystemSmsRequested, CrmEvents.SystemSmsRequested, s.TenantId, s.RooftopId, Guid.NewGuid(),
            DateTime.UtcNow, JsonSerializer.SerializeToElement(request, IntegrationEvent.JsonOptions));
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
            (row.SendAttempt, row.SendingStartedAt, row.SendLeaseUntil, row.SentAt, row.OutboundProviderMessageId));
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
        Assert.Equal((row.Id, s.OurNumber, s.Phone, Noon.AddMinutes(-5), GraceEnd), (asked.MessageId, asked.From, asked.To, asked.SentAfterUtc, asked.SentBeforeUtc));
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
        var sender = new SystemSmsSender(CrmTestData.Resolver(new FakeSettings(), time, sms, new NoEmail()), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);

        // An unknown outcome records nothing and does not throw: the claim stays Sending for the reaper.
        await HandleSystemSmsAsync(s, Guid.NewGuid(), sender);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((1, (DateTime?)Noon, (DateTime?)null), (row.SendAttempt, row.SendingStartedAt, row.SentAt));

        sms.Lookup = _ => new SendLookupResult.Found("SMsys1");
        await ReapAsync(s.TenantId, row.Id, Reaper(sms, new FixedTime(LeaseEnd.AddMinutes(1)), sender));
        row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(((DateTime?)Noon, "SMsys1", (DateTime?)null, (DateTime?)null), (row.SentAt, row.OutboundProviderMessageId, row.FailedAt, row.SendLeaseUntil));
        Assert.Equal(1, sms.Sends);
    }

    [Fact]
    public async Task System_text_is_sent_two_phase_and_once()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms();
        var time = new FixedTime(Noon);
        var sender = new SystemSmsSender(CrmTestData.Resolver(new FakeSettings(), time, sms, new NoEmail()), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);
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
        Assert.StartsWith("sms-", row.OutboundProviderMessageId, StringComparison.Ordinal);
        // A settled outcome cancels the reaper's job.
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, row.Id));
    }

    // ---------------------------------------------------------------- fix round 1

    private static SystemSmsSender SystemTexts(FakeSms sms, TimeProvider time) =>
        new(CrmTestData.Resolver(new FakeSettings(), time, sms, new NoEmail()), Revocations(time), CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);

    /// <summary>I1: the row changes while the lookup is in flight (a late outcome, or a requeue and a new claim): the reaper settles nothing.</summary>
    [Theory]
    [InlineData("late-outcome", "not-found")]
    [InlineData("late-outcome", "unknown")]
    [InlineData("reclaimed", "not-found")]
    [InlineData("reclaimed", "unknown")]
    public async Task Reaper_leaves_message_changed_during_lookup(string change, string answer)
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => answer == "not-found" ? new SendLookupResult.NotFound() : new SendLookupResult.Unknown() };
        await ClaimAsync(s, sms);
        var late = new FixedTime(GraceEnd.AddMinutes(1));
        sms.DuringLookup = async _ =>
        {
            var sender = Sender(sms, late);
            await using var db = TenantScope.Create(Sql, s.TenantId);
            if (change == "late-outcome")
            {
                Assert.Equal(SendOutcome.Sent, await sender.RecordOutcomeAsync(db, s.MessageId, 1, new ProviderSendResult("SMlate1"), null, Ct));
                return;
            }

            Assert.Equal(SendOutcome.Requeued,
                await sender.RecordOutcomeAsync(db, s.MessageId, 1, null, new ProviderSendException(ProviderFailureKind.Transient, "test-503"), Ct));
            await using var claimDb = TenantScope.Create(Sql, s.TenantId);
            Assert.Equal(2, (await sender.ClaimAsync(claimDb, s.MessageId, Ct))?.Attempt);
        };

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, late));

        Assert.Equal(1, sms.Lookups);
        var message = await MessageAsync(s.TenantId, s.MessageId);
        if (change == "late-outcome")
            Assert.Equal((DeliveryStatus.Sent, 1, "SMlate1"), (message.DeliveryStatus, message.SendAttempt, message.ProviderMessageId));
        else
            Assert.Equal((DeliveryStatus.Sending, 2, (DateTime?)late.Now, (DateTime?)late.Now.AddMinutes(5)),
                (message.DeliveryStatus, message.SendAttempt, message.SendingStartedAt, message.SendLeaseUntil));
        Assert.Empty(await FailureNotesAsync(s));
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));
    }

    /// <summary>I1 for system texts: a late outcome or a new claim during the lookup is kept; nothing is failed.</summary>
    [Theory]
    [InlineData("late-outcome", "not-found")]
    [InlineData("late-outcome", "unknown")]
    [InlineData("reclaimed", "not-found")]
    [InlineData("reclaimed", "unknown")]
    public async Task Reaper_leaves_system_text_changed_during_lookup(string change, string answer)
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms { OnSend = _ => throw new TimeoutException() };
        await HandleSystemSmsAsync(s, Guid.NewGuid(), SystemTexts(sms, new FixedTime(Noon)));
        var rowId = (await SystemRequestAsync(s.TenantId)).Id;
        var late = new FixedTime(GraceEnd.AddMinutes(1));
        sms.Lookup = _ => answer == "not-found" ? new SendLookupResult.NotFound() : new SendLookupResult.Unknown();
        sms.DuringLookup = async _ =>
        {
            var sender = SystemTexts(sms, late);
            await using var db = TenantScope.Create(Sql, s.TenantId);
            if (change == "late-outcome")
            {
                Assert.Equal(SendOutcome.Sent, await sender.RecordOutcomeAsync(db, rowId, 1, new ProviderSendResult("SMlate1"), null, Ct));
                return;
            }

            Assert.Equal(SendOutcome.Requeued,
                await sender.RecordOutcomeAsync(db, rowId, 1, null, new ProviderSendException(ProviderFailureKind.Transient, "test-503"), Ct));
            await HandleSystemSmsAsync(s, Guid.NewGuid(), sender);
        };

        await ReapAsync(s.TenantId, rowId, Reaper(sms, late, SystemTexts(sms, late)));

        Assert.Equal(1, sms.Lookups);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(((DateTime?)null, (string?)null), (row.FailedAt, row.FailureReason));
        if (change == "late-outcome")
            Assert.Equal((1, (DateTime?)late.Now, "SMlate1"), (row.SendAttempt, row.SentAt, row.OutboundProviderMessageId));
        else
            Assert.Equal((2, (DateTime?)late.Now, (DateTime?)null), (row.SendAttempt, row.SendingStartedAt, row.SentAt));
    }

    /// <summary>Final fix wave (T1): a status callback that proves acceptance while the lookup runs wins under the reaper's lock: Sent, never failed.</summary>
    [Fact]
    public async Task Reaper_settles_as_sent_when_a_callback_proved_acceptance_during_the_lookup()
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.Unknown() };
        await ClaimAsync(s, sms);
        sms.DuringLookup = async _ =>
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId);
            await Db.ExecAsync(admin, "UPDATE crm.Message SET PendingProviderMessageId = N'SMproven1', PendingProviderStatus = N'Delivered' WHERE Id = @m",
                ("@m", s.MessageId));
        };
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddMinutes(1))));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, "SMproven1"), (message.DeliveryStatus, message.ProviderMessageId));
        Assert.Empty(await FailureNotesAsync(s));
    }

    /// <summary>Final fix wave (T1, the system-text equivalent).</summary>
    [Fact]
    public async Task Reaper_settles_system_text_as_sent_when_a_callback_proved_acceptance_during_the_lookup()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms { OnSend = _ => throw new TimeoutException() };
        await HandleSystemSmsAsync(s, Guid.NewGuid(), SystemTexts(sms, new FixedTime(Noon)));
        var rowId = (await SystemRequestAsync(s.TenantId)).Id;
        sms.Lookup = _ => new SendLookupResult.NotFound();
        sms.DuringLookup = async _ =>
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId);
            await Db.ExecAsync(admin, "UPDATE crm.SystemSmsRequest SET PendingProviderMessageId = N'SMproven2', PendingProviderStatus = N'Sent' WHERE Id = @r",
                ("@r", rowId));
        };
        var late = new FixedTime(GraceEnd.AddMinutes(1));
        await ReapAsync(s.TenantId, rowId, Reaper(sms, late, SystemTexts(sms, late)));
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal(("SMproven2", (DateTime?)null), (row.OutboundProviderMessageId, row.FailedAt));
        Assert.NotNull(row.SentAt);
    }

    /// <summary>Final fix wave (T3): a lookup's Found whose provider id is already another row's is Unknown (failed after the grace, never Sent twice).</summary>
    [Fact]
    public async Task Reaper_rejects_a_found_id_already_settled_on_another_row()
    {
        var s = await SeedAsync();
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var conversationId = await db.Set<Message>().Where(m => m.Id == s.MessageId).Select(m => m.ConversationId).SingleAsync();
            db.Add(new Message
            {
                TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = s.Sender, ToAddress = s.Phone,
                Body = "On my way", DeliveryStatus = DeliveryStatus.Sent, SentAt = Noon.AddMinutes(-30), ProviderMessageId = "SMdup1",
                Purpose = MessagePurpose.Conversational,
            });
            await db.SaveChangesAsync();
        }
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.Found("SMdup1") };
        await ClaimAsync(s, sms);
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddMinutes(1))));
        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, (string?)null), (message.DeliveryStatus, message.ProviderMessageId));
        Assert.Contains(MessageSender.UnknownOutcomeReason, Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);
    }

    /// <summary>M1: a normal Sent outcome cancels the reaper's job.</summary>
    [Fact]
    public async Task Sent_outcome_cancels_reap_job()
    {
        var s = await SeedAsync();
        var sms = new FakeSms();
        var sender = Sender(sms, new FixedTime(Noon));
        SendClaim? claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = await sender.ClaimAsync(db, s.MessageId, Ct);
        Assert.Equal(LeaseEnd, await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));

        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim!, Ct));
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));
    }

    /// <summary>M2 (spec 7.1): an email's NotFound is unreliable, so it is Unknown: never requeued, failed after the grace.</summary>
    [Fact]
    public async Task Reaper_email_not_found_is_unknown()
    {
        var s = await SeedAsync(channel: ContactChannel.Email);
        var sms = new FakeSms();
        var email = new FakeEmail { Lookup = _ => new SendLookupResult.NotFound() };
        await ClaimAsync(s, sms, email);

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddSeconds(1)), email: email));

        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, 1), (message.DeliveryStatus, message.SendAttempt));
        Assert.Contains(MessageSender.UnknownOutcomeReason, Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));
        Assert.Equal(1, email.Lookups);
        Assert.Equal(0, sms.Lookups);
    }

    /// <summary>M3: once SendAttempt reaches MaxAttempts (default 3), a requeue (reaper NotFound, or a Transient outcome) fails instead.</summary>
    [Theory]
    [InlineData("reaper-not-found")]
    [InlineData("transient")]
    public async Task Requeue_at_max_attempts_fails(string path)
    {
        Assert.Equal(3, new SendOptions().MaxAttempts);
        var s = await SeedAsync(priorAttempts: 2);
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.NotFound() };
        if (path == "reaper-not-found")
        {
            await ClaimAsync(s, sms);
            await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(GraceEnd.AddSeconds(1))));
        }
        else
        {
            sms.OnSend = _ => throw new ProviderSendException(ProviderFailureKind.Transient, "test-503");
            await using var db = TenantScope.Create(Sql, s.TenantId);
            Assert.Equal(SendOutcome.Failed, await Sender(sms, new FixedTime(Noon)).SendAsync(db, s.MessageId, Ct));
        }

        var message = await MessageAsync(s.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, 3, (DateTime?)null), (message.DeliveryStatus, message.SendAttempt, message.SendLeaseUntil));
        Assert.Equal("send-attempts-exhausted", MessageSender.AttemptsExhaustedReason);
        Assert.Contains(MessageSender.AttemptsExhaustedReason, Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageSendJob, s.MessageId));
        // The outcome cancels the reaper's job (on the reaper path, SchedulerHost completes the running job itself).
        if (path == "transient")
            Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));
    }

    /// <summary>M7: a Sending row with no lease has an expired lease: looked up now, and failed once the grace from its claim is over.</summary>
    [Fact]
    public async Task Reaper_treats_missing_lease_as_expired()
    {
        var s = await SeedAsync();
        var sms = new FakeSms { Lookup = _ => new SendLookupResult.Unknown() };
        await ClaimAsync(s, sms);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await db.Set<Message>().Where(m => m.Id == s.MessageId).ExecuteUpdateAsync(u => u.SetProperty(m => m.SendLeaseUntil, (DateTime?)null));

        var early = Noon.AddMinutes(1);
        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(early)));
        Assert.Equal(1, sms.Lookups);
        Assert.Equal(Noon.AddMinutes(10), Assert.Single(sms.Asked).SentBeforeUtc);
        Assert.Equal(early.AddMinutes(1), await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, s.MessageId));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);

        await ReapAsync(s.TenantId, s.MessageId, Reaper(sms, new FixedTime(Noon.AddMinutes(10).AddSeconds(1))));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(s.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Contains(MessageSender.UnknownOutcomeReason, Assert.Single(await FailureNotesAsync(s)), StringComparison.Ordinal);
    }

    /// <summary>M6: a Transient system-text failure unclaims the row and rethrows; the redelivery sends it as attempt 2.</summary>
    [Fact]
    public async Task System_text_transient_failure_unclaims_and_retries()
    {
        var s = await SeedOptOutAsync();
        var calls = 0;
        var sms = new FakeSms
        {
            OnSend = _ => Interlocked.Increment(ref calls) == 1
                ? throw new ProviderSendException(ProviderFailureKind.Transient, "test-503")
                : Task.CompletedTask,
        };
        var sender = SystemTexts(sms, new FixedTime(Noon));
        var requestId = Guid.NewGuid();

        var thrown = await Assert.ThrowsAsync<ProviderSendException>(() => HandleSystemSmsAsync(s, requestId, sender));
        Assert.Equal(ProviderFailureKind.Transient, thrown.Kind);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((1, (DateTime?)null, (DateTime?)null, (DateTime?)null, (DateTime?)null),
            (row.SendAttempt, row.SendingStartedAt, row.SendLeaseUntil, row.SentAt, row.FailedAt));
        Assert.Null(await JobDueAsync(s.TenantId, CrmEvents.MessageReapJob, row.Id));

        await HandleSystemSmsAsync(s, requestId, sender);
        row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((2, (DateTime?)Noon), (row.SendAttempt, row.SentAt));
        Assert.Equal(2, sms.Sends);
    }

    /// <summary>M6: a HELP reply refused because the recipient opted out at the provider fails and records the provider OptOut.</summary>
    [Fact]
    public async Task Help_reply_opted_out_records_provider_optout()
    {
        var s = await SeedOptOutAsync();
        var phone = FictionalPhone();
        Guid rowId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var help = new SystemSmsRequest
            {
                TenantId = s.TenantId, RooftopId = s.RooftopId, To = phone, Kind = SystemSmsKinds.Help, ProviderMessageId = "SMhelp" + Guid.NewGuid().ToString("N"),
            };
            db.Add(help);
            await db.SaveChangesAsync();
            rowId = help.Id;
        }

        var sms = new FakeSms { OnSend = _ => throw new ProviderSendException(ProviderFailureKind.OptedOut, "twilio-21610") };
        await HandleSystemSmsAsync(s, new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.Help, s.RooftopId, SystemSmsRequestId: rowId),
            SystemTexts(sms, new FixedTime(Noon)));

        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<SystemSmsRequest>().AsNoTracking().SingleAsync(r => r.Id == rowId);
            Assert.Equal(((DateTime?)Noon, "provider-optout (twilio-21610)", (DateTime?)null), (row.FailedAt, row.FailureReason, row.SentAt));
            var optOut = await db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.ContactPoint == phone);
            Assert.Equal((ConsentStatus.OptOut, ContactChannel.Sms, MessageSender.ProviderOptOutSource, ConsentBasis.InboundInitiated, $"twilio-21610;system-sms:{rowId}"),
                (optOut.Status, optOut.Channel, optOut.Source, optOut.Basis, optOut.EvidenceRef));
        }

        Assert.Equal(1, sms.Sends);
    }

    /// <summary>M6: concurrent first deliveries of one confirmation race to insert its optout:{consentId} row; one provider call only.</summary>
    [Fact]
    public async Task Confirmation_first_insert_race_sends_once()
    {
        var s = await SeedOptOutAsync();
        var sms = new FakeSms();
        var sender = SystemTexts(sms, new FixedTime(Noon));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => HandleSystemSmsAsync(s, Guid.NewGuid(), sender))));

        Assert.Equal(1, sms.Sends);
        var row = await SystemRequestAsync(s.TenantId);
        Assert.Equal((SystemSmsSender.ConfirmationKeyPrefix + s.ConsentId.ToString("D"), 1, (DateTime?)Noon),
            (row.ProviderMessageId, row.SendAttempt, row.SentAt));
    }

    // ---------------------------------------------------------------- logging providers

    [Fact]
    public async Task Logging_providers_answer_lookups_from_their_own_sends()
    {
        var sms = new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance);
        var email = new LoggingEmailProvider(NullLogger<LoggingEmailProvider>.Instance);
        var sent = Guid.NewGuid();
        var other = Guid.NewGuid();
        var accepted = await sms.SendAsync(ProviderConnectionContext.None, new OutboundSms(sent, "+15550000000", "+15550000001", "Hi"), Ct);
        var mailed = await email.SendAsync(ProviderConnectionContext.None, new OutboundEmail(other, "a@dealer.example", "b@customer.example", "S", "<p>x</p>"), Ct);

        SendLookup Ask(Guid id) => new(id, "f", "t", new byte[32], Noon, Noon.AddMinutes(15));
        Assert.Equal(new SendLookupResult.Found(accepted.ProviderMessageId), await sms.LookupAsync(ProviderConnectionContext.None, Ask(sent), Ct));
        Assert.Equal(new SendLookupResult.NotFound(), await sms.LookupAsync(ProviderConnectionContext.None, Ask(other), Ct));
        Assert.Equal(new SendLookupResult.Found(mailed.ProviderMessageId), await email.LookupAsync(ProviderConnectionContext.None, Ask(other), Ct));
        Assert.Equal(new SendLookupResult.NotFound(), await email.LookupAsync(ProviderConnectionContext.None, Ask(sent), Ct));
        Assert.DoesNotContain("+1555", Ask(sent).ToString(), StringComparison.Ordinal);
    }
}
