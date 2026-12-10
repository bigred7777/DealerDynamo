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
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = Zone }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private const string Zone = "Eastern Standard Time";

    private sealed record Services(InboundMessageService Inbound, LeadReceivedHandler Handler, RevocationService Revocations, LeadProcessor Processor);

    /// <summary>The graph as the hosts build it, with the real enrollment stopper (stops the customer's automated steps).</summary>
    private static Services Build(ILoggerFactory? loggers = null)
    {
        loggers ??= NullLoggerFactory.Instance;
        var time = TimeProvider.System;
        var settings = new FakeSettings();
        var customers = new CustomerService(time);
        var enrollments = new EnrollmentService(time, loggers.CreateLogger<EnrollmentService>());
        var stopper = new ProcessEnrollmentStopper(enrollments);
        var revocations = new RevocationService(customers, settings, stopper, time, loggers.CreateLogger<RevocationService>());
        var processor = new LeadProcessor(customers, new LeadRouter(), enrollments, settings, time, loggers.CreateLogger<LeadProcessor>());
        var inbound = new InboundMessageService(customers, new LeadIntake(time), processor, revocations, stopper, time, loggers.CreateLogger<InboundMessageService>());
        return new Services(inbound, new LeadReceivedHandler(processor, inbound, loggers.CreateLogger<LeadReceivedHandler>(), time), revocations, processor);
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

    /// <summary>Runs the consumer over one outbox row as ConsumerHost does (its own transaction).</summary>
    private async Task ConsumeOneAsync(Guid tenantId, LeadReceivedHandler handler, OutboxMessage row)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId, row.CorrelationId,
            row.OccurredAt, JsonDocument.Parse(row.PayloadJson).RootElement.Clone()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Two_consumers_releasing_one_new_numbers_messages_make_one_customer()
    {
        // Final review C3: two Workers consume the two released messages of one new number at the same time. The first is held inside its
        // transaction just before it creates the customer, until the second has also got there (it cannot, with the point lock: it waits at
        // the lock instead) or two seconds pass. Without the lock both would decide "new sender" and make two customers or two leads.
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();
        var from = FictionalPhone();
        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "first", "P1" + Guid.NewGuid().ToString("N"))).Outcome);
        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "second", "P2" + Guid.NewGuid().ToString("N"))).Outcome);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        await RunReleaseAsync(tenantId);
        var rows = await OutboxAsync(tenantId, CrmEvents.LeadReceived);
        Assert.Equal(2, rows.Count);

        var arrivals = 0;
        var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sv.Processor.Checkpoint = async (step, _, _) =>
        {
            if (step != "before-customer")
                return;
            if (Interlocked.Increment(ref arrivals) == 1)
                await Task.WhenAny(secondArrived.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            else
                secondArrived.TrySetResult();
        };
        await Task.WhenAll(Task.Run(() => ConsumeOneAsync(tenantId, sv.Handler, rows[0])), Task.Run(() => ConsumeOneAsync(tenantId, sv.Handler, rows[1])));
        sv.Processor.Checkpoint = null;

        Assert.Equal(1, arrivals); // only the first processed a lead; the second matched the customer it made
        var messages = await InboundAsync(tenantId);
        Assert.Equal(["first", "second"], messages.Select(m => m.Body).Order(StringComparer.Ordinal));
        Assert.Single(messages.Select(m => m.ConversationId).Distinct());
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(lead.CustomerId, await ReadAsync(tenantId, db => db.Set<Conversation>().Select(c => c.CustomerId).SingleAsync()));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<CustomerPhone>().CountAsync(p => p.Number == from)));
        Assert.All(await RawAsync(tenantId), r => Assert.Equal(LeadRawPayloadStatus.Processed, r.ProcessingStatus));
    }

    private sealed class NoSms : ISmsProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) =>
            throw new InvalidOperationException("No send expected.");
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No send expected.");
    }

    [Fact]
    public async Task Held_text_then_stop_then_release_creates_the_lead_but_every_send_is_denied()
    {
        // Final review C1: an unknown sender's text is held while Suspended, then the sender texts STOP (honoured at once). On release the lead
        // is created, but neither an automated nor a staff text may go to that number.
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();
        var from = FictionalPhone();
        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "Is the truck still there", "P1" + Guid.NewGuid().ToString("N"))).Outcome);
        Assert.Equal(InboundOutcome.OptedOut, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, from, "STOP", "P2" + Guid.NewGuid().ToString("N"))).Outcome);

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        await RunReleaseAsync(tenantId);
        await ConsumeLeadsAsync(tenantId, sv.Handler);
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync());
        Assert.Equal(LeadStatus.New, lead.Status);

        var messages = CrmTestData.Messages(new FakeSettings(), TimeProvider.System, new NoSms(), new NoEmail());
        foreach (var purpose in new[] { MessagePurpose.Automated, MessagePurpose.Conversational })
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            var queued = await messages.QueueAsync(db, new SendMessageInput(lead.CustomerId, a, ContactChannel.Sms, from, null, "Hello again", null, lead.Id),
                purpose, new HashSet<Guid> { a }, Ct);
            Assert.Equal(QueueOutcome.Denied, queued.Outcome);
        }
        Assert.Empty(await ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Outbound).ToListAsync()));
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

    // ---------------------------------------------------------------- fix round 1: consent rules while suspended

    private Task<List<string>> OutboxKeysAsync(Guid tenantId) =>
        ReadAsync(tenantId, db => db.Set<OutboxMessage>().AsNoTracking().Select(m => m.RoutingKey).ToListAsync());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suspended_tier3_reply_from_known_customer_is_flagged_and_auto_converts(bool reactivatedFirst)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Known", phones: [phone]);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();

        var result = await SendAsync(sv, tenantId, a, ContactChannel.Sms, phone, "¿Pueden quitarme? dejen de escribirme?", "P" + Guid.NewGuid().ToString("N"));

        Assert.Equal((InboundOutcome.HeldQuietly, (Guid?)customerId), (result.Outcome, result.CustomerId));
        var message = Assert.Single(await InboundAsync(tenantId));
        var flag = await ReadAsync(tenantId, db => db.Set<PossibleRevocation>().AsNoTracking().SingleAsync());
        Assert.Equal((result.RevocationId, PossibleRevocationStatus.Open, PossibleRevocationTrigger.Phrase, (Guid?)message.Id, (Guid?)customerId),
            ((Guid?)flag.Id, flag.Status, flag.Trigger, flag.MessageId, flag.CustomerId));
        Assert.Equal(message.SentAt, flag.DetectedAt, TimeSpan.FromMilliseconds(5)); // detected on arrival
        // Its auto-convert job is due two business days from arrival, as for an active dealer.
        var due = (await Db.QueryAsync(Sql.AdminConnectionString,
                "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
                ("@t", tenantId), ("@k", CrmEvents.RevocationAutoConvertJob), ("@r", flag.Id)))
            .Select(r => (DateTime)r[0]!).Single();
        Assert.Equal(DealerPlatform.Crm.Time.BusinessDays.AddBusinessDays(flag.DetectedAt, RevocationService.AutoConvertBusinessDays,
            TimeZoneInfo.FindSystemTimeZoneById(Zone)), due, TimeSpan.FromMilliseconds(5));
        // Nobody is told in real time.
        Assert.Empty(await OutboxKeysAsync(tenantId));

        if (reactivatedFirst)
            await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Active);
        // The job at its due time (SchedulerHost runs it then): the phrase flag becomes an opt-out.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new RevocationAutoConvertJobHandler(sv.Revocations, NullLogger<RevocationAutoConvertJobHandler>.Instance).HandleAsync(
                new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.RevocationAutoConvertJob, flag.Id, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        Assert.Equal(PossibleRevocationStatus.AutoConverted,
            await ReadAsync(tenantId, db => db.Set<PossibleRevocation>().Where(r => r.Id == flag.Id).Select(r => r.Status).SingleAsync()));
        var optOut = await ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.Channel == ContactChannel.Sms && c.ContactPoint == phone));
        Assert.Equal((ConsentStatus.OptOut, RevocationService.AutoConvertSource, (Guid?)customerId), (optOut.Status, optOut.Source, optOut.CustomerId));
    }

    [Fact]
    public async Task Suspended_reply_stops_the_customers_enrollment()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        var sv = Build();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var template = new MessageTemplate { TenantId = tenantId, Name = "T " + Guid.NewGuid().ToString("N")[..6], Channel = ContactChannel.Sms, Body = "Checking in." };
            var process = new SalesProcess { TenantId = tenantId, Name = "P " + Guid.NewGuid().ToString("N")[..6] };
            db.AddRange(template, process);
            db.Add(new SalesProcessStep { TenantId = tenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Call, OffsetMinutes = 0, Title = "Call" });
            db.Add(new SalesProcessStep
            {
                TenantId = tenantId, SalesProcessId = process.Id, Sequence = 2, StepType = TaskType.Sms, OffsetMinutes = 1440, MessageTemplateId = template.Id, AutoSend = true,
            });
            await db.SaveChangesAsync();
        }
        // A lead from a provider while active: its customer is enrolled.
        var phone = FictionalPhone();
        var lead = new LeadReceived(LeadReceived.CurrentVersion, Guid.Empty, a, "AutoTrader", LeadSourceCategory.Internet, LeadType.Sales, null,
            new LeadPerson("Pat", "Enrolled", null, phone, null), null, null, null, null, null, null);
        Guid leadId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db, new IntakeInput(a, "adf", "adf-http",
                System.Text.Encoding.UTF8.GetBytes($"<adf>{Guid.NewGuid()}</adf>"), lead, null, null), IntakeOptions.Manual, Ct);
            leadId = (await sv.Processor.ProcessAsync(db, accepted.Lead!, Ct)).LeadId;
        }
        Task<ProcessEnrollment> EnrollmentAsync() => ReadAsync(tenantId, db => db.Set<ProcessEnrollment>().AsNoTracking().SingleAsync(e => e.LeadId == leadId));
        Assert.Equal(EnrollmentStatus.Active, (await EnrollmentAsync()).Status);
        var keysBefore = (await OutboxKeysAsync(tenantId)).Count;

        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        Assert.Equal(InboundOutcome.HeldQuietly,
            (await SendAsync(sv, tenantId, a, ContactChannel.Sms, phone, "Sounds good, what time works?", "P" + Guid.NewGuid().ToString("N"))).Outcome);

        var after = await EnrollmentAsync();
        Assert.Equal((EnrollmentStatus.Paused, EnrollmentStopReasons.CustomerReplied), (after.Status, after.StopReason));
        Assert.Equal(keysBefore, (await OutboxKeysAsync(tenantId)).Count); // no notification event
        Assert.Empty(await OutboxAsync(tenantId, CrmEvents.MessageReceived));
    }

    [Fact]
    public async Task Suspended_ordinary_reply_writes_no_notification_event()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Inactive");
        var phone = FictionalPhone();
        var email = $"known{Guid.NewGuid():N}@customer.example";
        await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Known", [email], [phone]);
        await CrmTestData.SetTenantStatusAsync(Sql, tenantId, TenantStatus.Suspended);
        var sv = Build();

        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Sms, phone, "Can I come Saturday?", "P" + Guid.NewGuid().ToString("N"))).Outcome);
        Assert.Equal(InboundOutcome.HeldQuietly, (await SendAsync(sv, tenantId, a, ContactChannel.Email, email, "Is it still there?", "P" + Guid.NewGuid().ToString("N"))).Outcome);

        Assert.Equal(2, (await InboundAsync(tenantId)).Count);
        Assert.Empty(await OutboxKeysAsync(tenantId));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<PossibleRevocation>().CountAsync()));
        Assert.Equal(0, await ReadAsync(tenantId, db => db.Set<Lead>().CountAsync()));
    }
}
