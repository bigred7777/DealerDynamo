using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.SendGrid;

/// <summary>
/// User decision 5 (spec 7.4, the <c>bounce</c> row): a SendGrid hard bounce (event <c>bounce</c>, type <c>bounce</c>) marks the
/// recipient's email contact points in the tenant undeliverable (<c>UndeliverableAt</c>, reason <c>hard-bounce</c>), also when it arrives
/// after Delivered; the next email to such a point fails at claim (<c>email-undeliverable</c>) before any provider call, for every purpose;
/// the flag clears when the address changes, when staff clear it, or with a dealer Written email opt-in.
/// </summary>
[Collection("platform")]
public sealed class UndeliverableEmailTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York (EST): inside the 08:00-21:00 window.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- webhook helpers (as SendGridEventTests)

    private sealed record Seeded(SendGridTenant SendGrid, Guid CustomerId, string Email, Guid MessageId, string XMessageId);

    private async Task<Seeded> SeedAsync(DeliveryStatus status = DeliveryStatus.Sent, string? email = null)
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        email ??= SendGridTenant.FictionalEmail();
        var customerId = await CrmTestData.CustomerAsync(Sql, t.TenantId, "Pat", "Zebulon", [email]);
        var xMessageId = "fakeX" + Guid.NewGuid().ToString("N")[..18];
        await using var db = TenantScope.Create(Sql, t.TenantId);
        var now = DateTime.UtcNow;
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Email, t.RooftopId, null, now.AddMinutes(-5), Ct);
        var message = new Message
        {
            TenantId = t.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = t.From, ToAddress = email,
            Subject = "Hello", Body = "<p>Hi</p>", DeliveryStatus = status, SentAt = now.AddMinutes(-5), Purpose = MessagePurpose.Conversational,
            ProviderMessageId = xMessageId, ConnectionId = t.ConnectionId, SendAttempt = 1, SendingStartedAt = now.AddMinutes(-5),
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(t, customerId, email, message.Id, xMessageId);
    }

    private static Dictionary<string, object?> Event(Seeded s, string kind, string? type = null, string? reason = null, string? eventId = null, long? timestamp = null)
    {
        var e = new Dictionary<string, object?>
        {
            ["email"] = s.Email, ["timestamp"] = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["event"] = kind,
            ["sg_event_id"] = eventId ?? "fakeEvt" + Guid.NewGuid().ToString("N")[..16],
            ["sg_message_id"] = s.XMessageId + ".filterdrecv-fake-1-AAAA-0.0",
            ["dp_message_id"] = s.MessageId.ToString("N"),
        };
        if (type is not null)
            e["type"] = type;
        if (reason is not null)
            e["reason"] = reason;
        return e;
    }

    private async Task PostAsync(SendGridTenant t, params Dictionary<string, object?>[] events)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(events));
        var timestamp = FakeSendGrid.Timestamp(_api.Time.GetUtcNow());
        var request = new HttpRequestMessage(HttpMethod.Post, SendGridEmailProvider.EventsPath(t.RouteKey)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation(SendGridSignature.SignatureHeader, FakeSendGrid.Sign(t.EventKey, timestamp, body));
        request.Headers.TryAddWithoutValidation(SendGridSignature.TimestampHeader, timestamp);
        var response = await _api.NewClient().SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}");
    }

    private async Task<List<CustomerEmail>> EmailsAsync(Guid tenantId, string address)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.Address == address).OrderBy(e => e.Id).ToListAsync();
    }

    private async Task<Message> MessageAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == id);
    }

    // ---------------------------------------------------------------- setting the flag

    [Fact]
    public async Task Hard_bounce_flags_every_matching_point_in_the_tenant_only()
    {
        var s = await SeedAsync();
        // The same address on a second customer of the tenant, and on a customer of another tenant.
        var second = await CrmTestData.CustomerAsync(Sql, s.SendGrid.TenantId, "Sam", "Zebulon", [s.Email]);
        var (otherTenant, _, _) = await CrmTestData.TenantAsync(Sql, "Sgo");
        await CrmTestData.CustomerAsync(Sql, otherTenant, "Pat", "Elsewhere", [s.Email]);

        var at = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds();
        await PostAsync(s.SendGrid, Event(s, "bounce", type: "bounce", reason: "550 5.1.1 fake mailbox text", timestamp: at));

        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Failed, "bounce"), (message.DeliveryStatus, message.ProviderFailureCode));
        var flagged = await EmailsAsync(s.SendGrid.TenantId, s.Email);
        Assert.Equal(2, flagged.Count);
        Assert.Contains(flagged, e => e.CustomerId == second);
        Assert.All(flagged, e => Assert.Equal(
            (DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime, UndeliverableEmails.HardBounceReason), (e.UndeliverableAt, e.UndeliverableReason)));
        Assert.All(await EmailsAsync(otherTenant, s.Email), e => Assert.Equal((null, null), (e.UndeliverableAt, e.UndeliverableReason)));
    }

    [Theory]
    [InlineData("bounce", "blocked", "fake blocked text", DeliveryStatus.Failed)]
    [InlineData("deferred", null, null, DeliveryStatus.Sent)]
    [InlineData("dropped", null, "Bounced Address", DeliveryStatus.Failed)]
    [InlineData("bounce", null, null, DeliveryStatus.Failed)] // no type: not proven hard; Failed (bounce) as before, address not flagged
    public async Task Other_failures_do_not_flag_the_address(string kind, string? type, string? reason, DeliveryStatus status)
    {
        var s = await SeedAsync();
        await PostAsync(s.SendGrid, Event(s, kind, type: type, reason: reason));
        Assert.Equal(status, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Null(Assert.Single(await EmailsAsync(s.SendGrid.TenantId, s.Email)).UndeliverableAt);
    }

    [Fact]
    public async Task Hard_bounce_with_another_provider_id_changes_nothing()
    {
        // Review fix round 1 (M7): matched by our id, but the provider id is not the send's: neither the message nor the address changes.
        var s = await SeedAsync();
        var bounce = Event(s, "bounce", type: "bounce");
        bounce["sg_message_id"] = "fakeXother" + Guid.NewGuid().ToString("N")[..12] + ".filterdrecv-fake-1-AAAA-0.0";
        await PostAsync(s.SendGrid, bounce);
        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sent, (string?)null), (message.DeliveryStatus, message.ProviderFailureCode));
        Assert.Null(Assert.Single(await EmailsAsync(s.SendGrid.TenantId, s.Email)).UndeliverableAt);
    }

    [Fact]
    public async Task Bounce_after_delivered_flags_and_keeps_delivered_and_is_idempotent()
    {
        var s = await SeedAsync(DeliveryStatus.Delivered);
        var bounce = Event(s, "bounce", type: "bounce", eventId: "fakeEvtLateBounce00001");
        await PostAsync(s.SendGrid, bounce);
        // Redelivered (SendGrid retries a batch): the receipt makes it a no-op.
        await PostAsync(s.SendGrid, bounce, bounce);

        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, (string?)null), (message.DeliveryStatus, message.ProviderFailureCode));
        var email = Assert.Single(await EmailsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal(UndeliverableEmails.HardBounceReason, email.UndeliverableReason);
        var firstAt = email.UndeliverableAt;
        Assert.NotNull(firstAt);

        await using var db = TenantScope.Create(Sql, s.SendGrid.TenantId);
        var notes = await db.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == DeliveryCallbackService.BouncedAfterDeliveryOutcome).Select(a => a.Body!).ToListAsync();
        var note = Assert.Single(notes);
        Assert.Contains(s.MessageId.ToString(), note, StringComparison.Ordinal);
        Assert.DoesNotContain("@", note, StringComparison.Ordinal);
        Assert.Equal(1, await db.Set<ProviderEventReceipt>().CountAsync());

        // A second, different hard bounce keeps the first time (the point was already flagged).
        await PostAsync(s.SendGrid, Event(s, "bounce", type: "bounce", timestamp: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Assert.Equal(firstAt, Assert.Single(await EmailsAsync(s.SendGrid.TenantId, s.Email)).UndeliverableAt);
    }

    // ---------------------------------------------------------------- the effect on sending (Logging provider, no API host)

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string>
            {
                [RooftopClock.SettingKey] = "Eastern Standard Time", [EmailFooter.PostalAddressKey] = "1 Main St, Springfield, IL 62701",
            }, [], new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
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

    private sealed class NoSms : ISmsProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) =>
            throw new InvalidOperationException("No SMS in these tests.");

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
    }

    private sealed record Local(Guid TenantId, Guid A, Guid CustomerId, Guid EmailId, string Email, string Sender);

    /// <summary>A tenant that may send email at rooftop A (Logging provider), and a customer whose email is flagged undeliverable.</summary>
    private async Task<Local> SeedLocalAsync(bool flagged = true)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Undeliv");
        var sender = $"crm-{Guid.NewGuid():N}@dealer.example";
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", sender, "crm");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a], ContactChannel.Email);
        var email = SendGridTenant.FictionalEmail();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [email]);
        await using var db = TenantScope.Create(Sql, tenantId);
        var row = await db.Set<CustomerEmail>().SingleAsync(e => e.CustomerId == customerId);
        if (flagged)
        {
            row.UndeliverableAt = Daytime.AddDays(-1);
            row.UndeliverableReason = UndeliverableEmails.HardBounceReason;
            await db.SaveChangesAsync();
        }

        return new Local(tenantId, a, customerId, row.Id, email, sender);
    }

    private async Task<Guid> QueueRowAsync(Local s, MessagePurpose purpose)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var conversationId = await Conversations.GetOrCreateAsync(db, s.CustomerId, ContactChannel.Email, s.A, "Hello", Daytime.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = s.Sender, ToAddress = s.Email,
            Subject = "Hello", Body = "<p>Hi</p>", DeliveryStatus = DeliveryStatus.Queued, SentAt = Daytime.AddMinutes(-1), Purpose = purpose,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }

    private static MessageSender Sender(IEmailProvider email, DateTime? now = null) =>
        CrmTestData.Sender(new FakeSettings(), new FixedTime(now ?? Daytime), new NoSms(), email);

    [Theory]
    [InlineData(MessagePurpose.Conversational)]
    [InlineData(MessagePurpose.Transactional)]
    [InlineData(MessagePurpose.Marketing)]
    public async Task Email_to_an_undeliverable_address_fails_at_claim_without_a_provider_call(MessagePurpose purpose)
    {
        var s = await SeedLocalAsync();
        var messageId = await QueueRowAsync(s, purpose);
        var email = new CountingEmail();
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Failed, await Sender(email).SendAsync(db, messageId, Ct));

        Assert.Equal(0, email.Calls);
        Assert.Equal((DeliveryStatus.Failed, 0), ((await MessageAsync(s.TenantId, messageId)).DeliveryStatus, (await MessageAsync(s.TenantId, messageId)).SendAttempt));
        await using var read = TenantScope.Create(Sql, s.TenantId);
        var note = await read.Set<Activity>().AsNoTracking().Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome)
            .Select(a => a.Body).SingleAsync();
        Assert.Equal($"Email message {messageId} was not sent: {UndeliverableEmails.SendDeniedReason}.", note);
    }

    [Fact]
    public async Task Queueing_to_an_undeliverable_address_is_denied_and_a_clear_address_sends()
    {
        var s = await SeedLocalAsync();
        var email = new CountingEmail();
        var messages = CrmTestData.Messages(new FakeSettings(), new FixedTime(Daytime), new NoSms(), email);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var queued = await messages.QueueAsync(db, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Email, s.Email, null, "<p>Hi</p>", "Hello"),
                MessagePurpose.Conversational, new HashSet<Guid> { s.A }, Ct);
            Assert.Equal((QueueOutcome.Denied, UndeliverableEmails.SendDeniedReason), (queued.Outcome, queued.Reason));
        }

        // Unflagged: the same send goes to the provider.
        var clear = await SeedLocalAsync(flagged: false);
        var messageId = await QueueRowAsync(clear, MessagePurpose.Conversational);
        await using (var db = TenantScope.Create(Sql, clear.TenantId))
            Assert.Equal(SendOutcome.Sent, await Sender(email).SendAsync(db, messageId, Ct));
        Assert.Equal(1, email.Calls);
    }

    [Fact]
    public async Task Automated_email_in_quiet_hours_to_an_undeliverable_address_fails_instead_of_deferring()
    {
        // Review fix round 1 (M7): 22:00 in New York, outside the window; an automated email would be deferred, but the flag fails it now.
        var s = await SeedLocalAsync();
        var messageId = await QueueRowAsync(s, MessagePurpose.Automated);
        var email = new CountingEmail();
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Failed, await Sender(email, new DateTime(2031, 1, 8, 3, 0, 0, DateTimeKind.Utc)).SendAsync(db, messageId, Ct));
        Assert.Equal(0, email.Calls);
        await using var read = TenantScope.Create(Sql, s.TenantId);
        Assert.Equal($"Email message {messageId} was not sent: {UndeliverableEmails.SendDeniedReason}.", await read.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body).SingleAsync());
    }

    [Fact]
    public async Task Opted_out_and_undeliverable_is_reported_as_opted_out()
    {
        // Review fix round 1 (M4): consent's denial comes first, at queue and at claim.
        var s = await SeedLocalAsync();
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = s.CustomerId, Channel = ContactChannel.Email, ContactPoint = s.Email, Status = ConsentStatus.OptOut,
                Source = "test", CapturedAt = Daytime.AddDays(-1), Basis = ConsentBasis.InboundInitiated,
            });
            await db.SaveChangesAsync();
        }

        var email = new CountingEmail();
        var messages = CrmTestData.Messages(new FakeSettings(), new FixedTime(Daytime), new NoSms(), email);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var queued = await messages.QueueAsync(db, new SendMessageInput(s.CustomerId, s.A, ContactChannel.Email, s.Email, null, "<p>Hi</p>", "Hello"),
                MessagePurpose.Conversational, new HashSet<Guid> { s.A }, Ct);
            Assert.Equal((QueueOutcome.Denied, ConsentPolicy.EmailOptedOut), (queued.Outcome, queued.Reason));
        }

        var messageId = await QueueRowAsync(s, MessagePurpose.Conversational);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendOutcome.Failed, await Sender(email).SendAsync(db, messageId, Ct));
        await using var read = TenantScope.Create(Sql, s.TenantId);
        Assert.Equal($"Email message {messageId} was not sent: {ConsentPolicy.EmailOptedOut}.", await read.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body).SingleAsync());
    }

    [Fact]
    public async Task Campaign_skips_an_undeliverable_recipient_with_the_reason()
    {
        var s = await SeedLocalAsync();
        Guid campaignId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var template = new MessageTemplate { TenantId = s.TenantId, Name = "Spring", Channel = ContactChannel.Email, Subject = "Spring", Body = "<p>Hi</p>" };
            db.Add(template);
            var campaign = new Campaign
            {
                TenantId = s.TenantId, RooftopId = s.A, Name = "Spring", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
                MessageTemplateId = template.Id, AudienceAllRooftops = true, SegmentDefinitionJson = "{}",
            };
            db.Add(campaign);
            db.Add(new CampaignAudience { TenantId = s.TenantId, CampaignId = campaign.Id, CustomerId = s.CustomerId });
            await db.SaveChangesAsync();
            campaignId = campaign.Id;
        }

        var settings = new FakeSettings();
        var time = new FixedTime(Daytime);
        var email = new CountingEmail();
        var handler = new CampaignSendJobHandler(CrmTestData.Messages(settings, time, new NoSms(), email), CrmTestData.Resolver(settings, time, new NoSms(), email),
            CrmTestData.Allowance(settings), CrmTestData.Tokens(), settings, time, new CampaignSendOptions(), NullLogger<CampaignSendJobHandler>.Instance);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), s.TenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        await using var read = TenantScope.Create(Sql, s.TenantId);
        var send = await read.Set<CampaignSend>().AsNoTracking().SingleAsync(x => x.CampaignId == campaignId);
        Assert.Equal((CampaignSendStatus.Skipped, UndeliverableEmails.SendDeniedReason, (Guid?)null), (send.Status, send.Error, send.MessageId));
        Assert.Equal(0, email.Calls);
    }

    // ---------------------------------------------------------------- clearing the flag

    [Fact]
    public void Changing_the_address_clears_the_flag()
    {
        var email = new CustomerEmail { Address = "old@example.com", UndeliverableAt = Daytime, UndeliverableReason = UndeliverableEmails.HardBounceReason };
        email.Address = "old@example.com";
        Assert.Equal((Daytime, UndeliverableEmails.HardBounceReason), (email.UndeliverableAt, email.UndeliverableReason));
        email.Address = "new@example.com";
        Assert.Equal((null, null), (email.UndeliverableAt, email.UndeliverableReason));
    }

    [Fact]
    public void An_initialiser_that_sets_the_flag_before_the_address_keeps_it()
    {
        // Review fix round 1 (M6): only a change of an existing address clears.
        var email = new CustomerEmail { UndeliverableAt = Daytime, UndeliverableReason = UndeliverableEmails.HardBounceReason, Address = "pat@example.com" };
        Assert.Equal((Daytime, UndeliverableEmails.HardBounceReason), (email.UndeliverableAt, email.UndeliverableReason));
    }

    [Fact]
    public async Task Changing_the_address_clears_the_flag_when_saved()
    {
        var s = await SeedLocalAsync();
        var replacement = SendGridTenant.FictionalEmail("new");
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<CustomerEmail>().SingleAsync(e => e.Id == s.EmailId);
            // Loading the row does not clear it (EF materialises through the backing field).
            Assert.NotNull(row.UndeliverableAt);
            row.Address = replacement;
            await db.SaveChangesAsync();
        }

        var saved = Assert.Single(await EmailsAsync(s.TenantId, replacement));
        Assert.Equal((null, null), (saved.UndeliverableAt, saved.UndeliverableReason));
    }

    [Fact]
    public async Task Dealer_written_email_optin_clears_every_matching_point_in_the_same_transaction()
    {
        var s = await SeedLocalAsync();
        var second = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Sam", "Zebulon", [s.Email]);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<CustomerEmail>().SingleAsync(e => e.CustomerId == second);
            row.UndeliverableAt = Daytime;
            row.UndeliverableReason = UndeliverableEmails.HardBounceReason;
            await db.SaveChangesAsync();
        }

        var customers = new CustomerService(TimeProvider.System);
        // Opt-ins that never clear: verbal, a third party's, and an opt-out.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Verbal, "showroom", null, ConsentCapturedBy.Dealer, token), Ct);
            await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Written, "lead:Fake", "lead:1", ConsentCapturedBy.ThirdPartyLead, token), Ct);
        }

        Assert.All(await EmailsAsync(s.TenantId, s.Email), e => Assert.NotNull(e.UndeliverableAt));

        // A Written opt-in whose transaction rolls back clears nothing.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email, ConsentStatus.OptIn, ConsentBasis.Written, "web-form", "form:7",
                ConsentCapturedBy.Dealer, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.RollbackAsync(Ct);
        }

        Assert.All(await EmailsAsync(s.TenantId, s.Email), e => Assert.NotNull(e.UndeliverableAt));

        // The dealer's Written opt-in (the one that lifts SendGrid's bounce suppression) clears both points.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Written, "web-form", "form:8", ConsentCapturedBy.Dealer, token), Ct);
        Assert.All(await EmailsAsync(s.TenantId, s.Email), e => Assert.Equal((null, null), (e.UndeliverableAt, e.UndeliverableReason)));
    }

    [Fact]
    public async Task Staff_clear_the_flag_through_the_api_per_address_and_it_is_audited()
    {
        var s = await SeedLocalAsync();
        // A second customer of the tenant with the same address, also flagged (as a hard bounce flags them).
        var second = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Sam", "Zebulon", [s.Email]);
        Guid secondEmailId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<CustomerEmail>().SingleAsync(e => e.CustomerId == second);
            row.UndeliverableAt = Daytime;
            row.UndeliverableReason = UndeliverableEmails.HardBounceReason;
            await db.SaveChangesAsync();
            secondEmailId = row.Id;
        }

        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, user.UserId, ["customer.read", "customer.write"], s.A);
        var reader = await TestSignIn.CreateAsync(Sql, _api.NewClient, s.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, s.TenantId, reader.UserId, ["customer.read"], s.A);
        var path = $"/api/customers/{s.CustomerId}/emails/{s.EmailId}/undeliverable";

        // The customer read model shows the flag.
        var view = await user.Client.GetFromJsonAsync<JsonElement>($"/api/customers/{s.CustomerId}");
        var shown = Assert.Single(view.GetProperty("emails").EnumerateArray());
        Assert.Equal(UndeliverableEmails.HardBounceReason, shown.GetProperty("undeliverableReason").GetString());
        Assert.Equal(Daytime.AddDays(-1), shown.GetProperty("undeliverableAt").GetDateTime().ToUniversalTime());

        // Same auth as editing the customer; another customer's email id is 404.
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.DeleteAsync(path)).StatusCode);
        var other = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Other", "Person", [SendGridTenant.FictionalEmail("other")]);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Client.DeleteAsync($"/api/customers/{other}/emails/{s.EmailId}/undeliverable")).StatusCode);
        Assert.All(await EmailsAsync(s.TenantId, s.Email), e => Assert.NotNull(e.UndeliverableAt));

        // Review fix round 1 (M5): one clear clears every point of the tenant with the address.
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.DeleteAsync(path)).StatusCode);
        Assert.All(await EmailsAsync(s.TenantId, s.Email), e => Assert.Equal((null, null), (e.UndeliverableAt, e.UndeliverableReason)));
        // Idempotent: clearing a clear address is 204 and writes no second audit row nor event.
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.DeleteAsync(path)).StatusCode);

        view = await user.Client.GetFromJsonAsync<JsonElement>($"/api/customers/{s.CustomerId}");
        shown = Assert.Single(view.GetProperty("emails").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("undeliverableAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("undeliverableReason").ValueKind);

        await using var db2 = TenantScope.Create(Sql, s.TenantId);
        var audits = await db2.Set<AuditLog>().AsNoTracking().Where(a => a.Action == UndeliverableEmails.ClearedAuditAction).ToListAsync();
        Assert.Equal(new[] { s.EmailId, secondEmailId }.OrderBy(x => x), audits.Select(a => a.EntityId).OrderBy(x => x));
        Assert.All(audits, a =>
        {
            Assert.Equal((nameof(CustomerEmail), (Guid?)user.UserId), (a.EntityType, a.UserId));
            Assert.DoesNotContain("@", a.AfterJson ?? "", StringComparison.Ordinal);
        });

        // Review fix round 1 (I2): exactly one bounce-clear event, ids only.
        var events = await db2.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == CrmEvents.EmailBounceClear).Select(m => m.PayloadJson).ToListAsync();
        var payload = Assert.Single(events);
        Assert.Equal(s.EmailId, JsonDocument.Parse(payload).RootElement.GetProperty("customerEmailId").GetGuid());
        Assert.DoesNotContain("@", payload, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- the bounce-clear consumer (review fix round 1, I2)

    private async Task<FakeSendGrid> HandleBounceClearAsync(Guid tenantId, Guid emailId, bool withParentKey = true, FakeSendGrid? fake = null)
    {
        fake ??= new FakeSendGrid();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(withParentKey ? new Dictionary<string, string?> { [MessagingProviders.SendGridParentApiKeyKey] = ApiFactory.SendGridParentApiKey } : [])
            .Build();
        var sync = new SendGridSuppressionSync(new SendGridClient(fake.Factory), _api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            configuration, NullLogger<SendGridSuppressionSync>.Instance);
        var handler = new EmailBounceClearHandler(sync, NullLogger<EmailBounceClearHandler>.Instance);
        Assert.Equal(("crm-email-bounce-clear", "crm:" + CrmEvents.EmailBounceClear), (handler.Name, Assert.Single(handler.Bindings)));
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.EmailBounceClear, CrmEvents.EmailBounceClear, tenantId, null, Guid.NewGuid(),
            DateTime.UtcNow, JsonSerializer.SerializeToElement(new EmailBounceClearEvent(emailId), IntegrationEvent.JsonOptions));
        await using var db = TenantScope.Create(Sql, tenantId);
        await handler.HandleAsync(e, db, Ct);
        return fake;
    }

    [Fact]
    public async Task Bounce_clear_deletes_only_the_bounce_suppression()
    {
        var s = await SeedAsync();
        Guid emailId;
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
            emailId = await db.Set<CustomerEmail>().Where(e => e.CustomerId == s.CustomerId).Select(e => e.Id).SingleAsync();

        var fake = await HandleBounceClearAsync(s.SendGrid.TenantId, emailId);
        var seen = Assert.Single(fake.Requests);
        Assert.Equal($"DELETE https://api.sendgrid.com/v3/suppression/bounces/{Uri.EscapeDataString(s.Email)}", $"{seen.Method} {seen.Uri.AbsoluteUri}");
        Assert.Equal(("Bearer " + ApiFactory.SendGridParentApiKey, FakeSendGrid.Subuser), (seen.Authorization, seen.OnBehalfOf));

        // Not on the list (404) is done; a retry of the same event is the same single DELETE.
        await HandleBounceClearAsync(s.SendGrid.TenantId, emailId, fake: new FakeSendGrid { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) });
        // A 5xx throws so the consumer host retries.
        await Assert.ThrowsAnyAsync<Exception>(() => HandleBounceClearAsync(s.SendGrid.TenantId, emailId,
            fake: new FakeSendGrid { Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) }));

        // Flagged again since (a new hard bounce): nothing is lifted.
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var row = await db.Set<CustomerEmail>().SingleAsync(e => e.Id == emailId);
            row.UndeliverableAt = DateTime.UtcNow;
            row.UndeliverableReason = UndeliverableEmails.HardBounceReason;
            await db.SaveChangesAsync();
        }

        Assert.Empty((await HandleBounceClearAsync(s.SendGrid.TenantId, emailId)).Requests);
    }

    [Fact]
    public async Task Bounce_clear_without_a_sendgrid_connection_does_nothing_quietly()
    {
        // The Logging provider: no SendGrid connection, and no parent key configured either.
        var s = await SeedLocalAsync(flagged: false);
        Assert.Empty((await HandleBounceClearAsync(s.TenantId, s.EmailId, withParentKey: false)).Requests);
    }
}
