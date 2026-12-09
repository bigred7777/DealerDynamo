using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Endpoints = DealerPlatform.Api.Endpoints.Crm.ProviderWebhookEndpoints;

namespace DealerPlatform.Crm.Tests.Messaging.SendGrid;

/// <summary>
/// Plan 4 Task 11 (spec 7.4): SendGrid's signed event webhook on the real API host (<c>/webhooks/sendgrid/{routeKey}/events</c>): ECDSA
/// verification over the raw body with a 5-minute replay window, the event table, batches processed one event per transaction, dedupe by
/// <c>sg_event_id</c>, matching by <c>dp_message_id</c>; and the suppression sync a Written email opt-in triggers through the outbox.
/// </summary>
[Collection("platform")]
public sealed class SendGridEventTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private const int IpLimit = DealerPlatform.Api.Endpoints.Crm.MessageWebhookEndpoints.PerIpFailureLimit;
    private const int RouteLimit = Endpoints.PerRouteKeyFailureLimit;

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(SendGridTenant SendGrid, Guid CustomerId, string Email, Guid MessageId, string XMessageId);

    /// <summary>A SendGrid tenant, a customer with an email and one outbound email Sent on the connection (X-Message-Id recorded).</summary>
    private async Task<Seeded> SeedAsync(DeliveryStatus status = DeliveryStatus.Sent, bool withProviderId = true)
    {
        var t = await SendGridTenant.CreateAsync(_api, Sql);
        var email = SendGridTenant.FictionalEmail();
        var customerId = await CrmTestData.CustomerAsync(Sql, t.TenantId, "Pat", "Zebulon", [email]);
        var xMessageId = "fakeX" + Guid.NewGuid().ToString("N")[..18];
        await using var db = TenantScope.Create(Sql, t.TenantId);
        var now = DateTime.UtcNow;
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Email, t.RooftopId, null, now.AddMinutes(-5), Ct);
        var message = new Message
        {
            TenantId = t.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = t.From, ToAddress = email,
            Subject = "Hello", Body = "<p>Hi</p>", DeliveryStatus = status, SentAt = now.AddMinutes(-5), Purpose = MessagePurpose.Conversational,
            ProviderMessageId = withProviderId ? xMessageId : null, ConnectionId = t.ConnectionId, SendAttempt = 1,
            SendingStartedAt = now.AddMinutes(-5),
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(t, customerId, email, message.Id, xMessageId);
    }

    /// <summary>One SendGrid event as the webhook posts it (custom args are flattened into the event; sg_message_id extends X-Message-Id).</summary>
    private static Dictionary<string, object?> Event(Seeded s, string kind, string? eventId = null, Guid? ourId = null, string? type = null, string? reason = null)
    {
        var e = new Dictionary<string, object?>
        {
            ["email"] = s.Email, ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["event"] = kind,
            ["sg_event_id"] = eventId ?? "fakeEvt" + Guid.NewGuid().ToString("N")[..16],
            ["sg_message_id"] = s.XMessageId + ".filterdrecv-fake-1-AAAA-0.0",
            ["dp_message_id"] = (ourId ?? s.MessageId).ToString("N"),
            ["smtp-id"] = "<fake@sendgrid.example>",
        };
        if (type is not null)
            e["type"] = type;
        if (reason is not null)
            e["reason"] = reason;
        return e;
    }

    private static string Batch(params Dictionary<string, object?>[] events) => JsonSerializer.Serialize(events);

    /// <summary>POSTs <paramref name="json"/> to the connection's events URL, signed with its event key at the API host's clock.</summary>
    private async Task<HttpResponseMessage> PostAsync(
        SendGridTenant t, string json, ECDsa? key = null, TimeSpan? age = null, string? signature = null, string? routeKey = null,
        string contentType = "application/json", bool signed = true, Action<HttpRequestMessage>? configure = null)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var timestamp = FakeSendGrid.Timestamp(_api.Time.GetUtcNow() - (age ?? TimeSpan.Zero));
        var request = new HttpRequestMessage(HttpMethod.Post, SendGridEmailProvider.EventsPath(routeKey ?? t.RouteKey))
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        if (signed)
        {
            request.Headers.TryAddWithoutValidation(SendGridSignature.SignatureHeader, signature ?? FakeSendGrid.Sign(key ?? t.EventKey, timestamp, body));
            request.Headers.TryAddWithoutValidation(SendGridSignature.TimestampHeader, timestamp);
        }

        configure?.Invoke(request);
        return await _api.NewClient().SendAsync(request);
    }

    private static async Task AssertOkAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {text}");
    }

    private async Task<Message> MessageAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private async Task<List<ContactConsent>> OptOutsAsync(Guid tenantId, string email)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ContactConsent>().AsNoTracking()
            .Where(c => c.Channel == ContactChannel.Email && c.ContactPoint == email && c.Status == ConsentStatus.OptOut).ToListAsync();
    }

    private async Task<int> ReceiptsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderEventReceipt>().CountAsync();
    }

    private async Task<int> EmailUnitsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessageUsage>().Where(u => u.Channel == ProviderChannel.Email).SumAsync(u => (int?)u.Units) ?? 0;
    }

    // ---------------------------------------------------------------- the event table (spec 7.4)

    [Theory]
    [InlineData("processed", null, null, DeliveryStatus.Sent, null, null, true)]
    [InlineData("delivered", null, null, DeliveryStatus.Delivered, null, null, true)]
    [InlineData("deferred", null, null, DeliveryStatus.Sent, null, null, true)]
    [InlineData("bounce", "bounce", "550 5.1.1 fake mailbox text", DeliveryStatus.Failed, "bounce", null, true)]
    [InlineData("bounce", null, null, DeliveryStatus.Failed, "bounce", null, true)]
    [InlineData("bounce", "blocked", "fake blocked text", DeliveryStatus.Failed, "blocked", null, true)]
    [InlineData("dropped", null, "Bounced Address", DeliveryStatus.Failed, "dropped-bounced-address", null, true)]
    [InlineData("unsubscribe", null, null, DeliveryStatus.Sent, null, EmailOptOutSources.Unsubscribe, true)]
    [InlineData("group_unsubscribe", null, null, DeliveryStatus.Sent, null, EmailOptOutSources.Unsubscribe, true)]
    [InlineData("spamreport", null, null, DeliveryStatus.Sent, "spamreport", EmailOptOutSources.Spam, true)]
    [InlineData("open", null, null, DeliveryStatus.Sent, null, null, false)]
    [InlineData("click", null, null, DeliveryStatus.Sent, null, null, false)]
    [InlineData("group_resubscribe", null, null, DeliveryStatus.Sent, null, null, false)]
    public async Task Event_mapping_table(
        string kind, string? type, string? reason, DeliveryStatus status, string? code, string? optOutSource, bool recorded)
    {
        var s = await SeedAsync();
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, kind, type: type, reason: reason))));

        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((status, code), (message.DeliveryStatus, message.ProviderFailureCode));
        var optOuts = await OptOutsAsync(s.SendGrid.TenantId, s.Email);
        if (optOutSource is null)
            Assert.Empty(optOuts);
        else
        {
            // Recorded as Twilio's provider opt-out is (R2): InboundInitiated, evidence "{event};message:{id}", credited to the customer.
            var optOut = Assert.Single(optOuts);
            Assert.Equal((optOutSource, $"{kind};message:{s.MessageId}", ConsentBasis.InboundInitiated, (Guid?)s.CustomerId),
                (optOut.Source, optOut.EvidenceRef, optOut.Basis, optOut.CustomerId));
        }

        // Ignored events (open, click, a resubscribe) leave no receipt; every mapped event leaves one.
        Assert.Equal(recorded ? 1 : 0, await ReceiptsAsync(s.SendGrid.TenantId));
        // No event ever meters again: the send was metered at its Sent transition (none here, the row was seeded Sent).
        Assert.Equal(0, await EmailUnitsAsync(s.SendGrid.TenantId));
    }

    [Fact]
    public async Task Dropped_marks_failed_with_reason()
    {
        // SendGrid's documented reasons become slugs; anything else (which could carry an address) is plain "dropped".
        foreach (var (reason, code) in new[]
                 {
                     ("Spam Reporting Address", "dropped-spam-reporting-address"),
                     ("Unsubscribed Address", "dropped-unsubscribed-address"),
                     ("Invalid", "dropped-invalid"),
                     ("Some new reason about pat@example.com", "dropped"),
                 })
        {
            var s = await SeedAsync();
            await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "dropped", reason: reason))));
            var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
            Assert.Equal((DeliveryStatus.Failed, code), (message.DeliveryStatus, message.ProviderFailureCode));
        }

        // Dropped after Delivered is ignored (Failed never replaces Delivered).
        var delivered = await SeedAsync(DeliveryStatus.Delivered);
        await AssertOkAsync(await PostAsync(delivered.SendGrid, Batch(Event(delivered, "dropped", reason: "Bounced Address"))));
        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(delivered.SendGrid.TenantId, delivered.MessageId)).DeliveryStatus);

        // A drop for a send the reaper gave up on (Failed, no provider id): the provider id and the reason are recorded, never resent.
        var given = await SeedAsync(DeliveryStatus.Failed, withProviderId: false);
        await AssertOkAsync(await PostAsync(given.SendGrid, Batch(Event(given, "dropped", reason: "Bounced Address"))));
        var after = await MessageAsync(given.SendGrid.TenantId, given.MessageId);
        Assert.Equal((DeliveryStatus.Failed, given.XMessageId, "dropped-bounced-address"), (after.DeliveryStatus, after.ProviderMessageId, after.ProviderFailureCode));
        Assert.Equal(0, await EmailUnitsAsync(given.SendGrid.TenantId));
    }

    [Fact]
    public async Task Spamreport_opts_out_and_pauses_marketing()
    {
        var s = await SeedAsync(DeliveryStatus.Delivered);
        Guid enrollmentId;
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var process = new SalesProcess { Id = Guid.NewGuid(), TenantId = s.SendGrid.TenantId, Name = "Cadence " + Guid.NewGuid().ToString("N")[..6] };
            var source = new LeadSource { Id = Guid.NewGuid(), TenantId = s.SendGrid.TenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
            var step = new SalesProcessStep
            {
                Id = Guid.NewGuid(), TenantId = s.SendGrid.TenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Email, AutoSend = true, OffsetMinutes = 60,
            };
            var lead = new Lead
            {
                Id = Guid.NewGuid(), TenantId = s.SendGrid.TenantId, RooftopId = s.SendGrid.RooftopId, CustomerId = s.CustomerId, LeadSourceId = source.Id,
                Type = LeadType.Sales, Status = LeadStatus.Working, ReceivedAt = DateTime.UtcNow.AddDays(-1),
            };
            var enrollment = new ProcessEnrollment
            {
                TenantId = s.SendGrid.TenantId, SalesProcessId = process.Id, LeadId = lead.Id, CurrentStepId = step.Id,
                CurrentStepDueAt = DateTime.UtcNow.AddHours(1), Status = EnrollmentStatus.Active, EnrolledAt = DateTime.UtcNow.AddDays(-1),
            };
            db.AddRange(process, source, step, lead, enrollment);
            await db.SaveChangesAsync();
            enrollmentId = enrollment.Id;
        }

        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "spamreport"))));

        var optOut = Assert.Single(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal((EmailOptOutSources.Spam, $"spamreport;message:{s.MessageId}", ConsentBasis.InboundInitiated, (Guid?)s.CustomerId),
            (optOut.Source, optOut.EvidenceRef, optOut.Basis, optOut.CustomerId));
        // Complaint accounting: the message keeps Delivered and carries "spamreport".
        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, "spamreport"), (message.DeliveryStatus, message.ProviderFailureCode));
        // Ruling 4: the active automated enrollment is Paused with the existing opt-out reason (no further automated email).
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var enrollment = await db.Set<ProcessEnrollment>().AsNoTracking().SingleAsync(e => e.Id == enrollmentId);
            Assert.Equal((EnrollmentStatus.Paused, EnrollmentStopReasons.OptedOut), (enrollment.Status, enrollment.StopReason));
        }

        // The CRM now refuses the address for anything but a customer-given re-opt-in.
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var refused = await LeadTransaction.RunAsync(db, token => new CustomerService(TimeProvider.System).RecordConsentAsync(db, s.CustomerId,
                ContactChannel.Email, s.Email, ConsentStatus.OptIn, ConsentBasis.Verbal, "staff", null, ConsentCapturedBy.Dealer, token), Ct);
            Assert.Equal(CustomerService.OptedOutRefusal, refused.Refused);
        }

        // No personal data in any log line: ids and reason codes only.
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains(s.Email, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Closed)]
    public async Task Signed_delivery_and_unsubscribe_events_apply_while_inactive(TenantStatus status)
    {
        // Final review C1: the signed provider route keeps working for an inactive dealer: delivery status and unsubscribes are recorded.
        var s = await SeedAsync();
        await CrmTestData.SetTenantStatusAsync(Sql, s.SendGrid.TenantId, status);

        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "delivered"), Event(s, "unsubscribe"))));

        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);
        var optOut = Assert.Single(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal((EmailOptOutSources.Unsubscribe, (Guid?)s.CustomerId), (optOut.Source, optOut.CustomerId));
        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains(s.Email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Duplicate_sendgrid_event_is_idempotent()
    {
        var s = await SeedAsync();
        var unsubscribe = Event(s, "unsubscribe", eventId: "fakeEvtDuplicate000001");
        var delivered = Event(s, "delivered", eventId: "fakeEvtDuplicate000002");

        // Twice in one batch, then the whole batch redelivered (SendGrid retries a batch it did not see answered).
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(unsubscribe, delivered, unsubscribe)));
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(unsubscribe, delivered)));

        Assert.Single(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);
        await using var db = TenantScope.Create(Sql, s.SendGrid.TenantId);
        Assert.Equal(["fakeEvtDuplicate000001", "fakeEvtDuplicate000002"],
            await db.Set<ProviderEventReceipt>().Where(r => r.Provider == ProviderKind.SendGrid).OrderBy(r => r.EventId).Select(r => r.EventId).ToListAsync());
    }

    // ---------------------------------------------------------------- batches and matching (rulings 2 and 3)

    [Fact]
    public async Task Batch_applies_good_events_and_skips_the_rest()
    {
        var s = await SeedAsync();
        var other = await SeedAsync();
        var unknown = Event(s, "delivered", ourId: Guid.NewGuid());
        unknown["sg_message_id"] = "fakeXunknown.filter";
        var noEventId = Event(s, "bounce");
        noEventId.Remove("sg_event_id");
        var noMessageId = Event(s, "bounce");
        noMessageId.Remove("sg_message_id");
        // Another tenant's message id, correctly signed for this connection: verified, but changes nothing there (ruling 3).
        var crossTenant = Event(other, "bounce");
        var good = Event(s, "delivered");

        var response = await PostAsync(s.SendGrid, JsonSerializer.Serialize(new object[] { unknown, noEventId, noMessageId, "not an event", 42, crossTenant, good }));
        await AssertOkAsync(response);

        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(other.SendGrid.TenantId, other.MessageId)).DeliveryStatus);
        Assert.Equal(0, await ReceiptsAsync(other.SendGrid.TenantId));
        // The unknown message's event and the good one are receipted (one per translated event); the malformed ones never were.
        Assert.Equal(3, await ReceiptsAsync(s.SendGrid.TenantId));

        Assert.DoesNotContain(_api.Logs.Entries, l => l.AllText.Contains(s.Email, StringComparison.OrdinalIgnoreCase)
            || l.AllText.Contains(other.Email, StringComparison.OrdinalIgnoreCase));

        // A verified body that is not an array of events: 200, nothing applied.
        await AssertOkAsync(await PostAsync(s.SendGrid, """{"event":"delivered"}"""));
    }

    [Fact]
    public async Task Event_from_another_connection_changes_nothing()
    {
        var s = await SeedAsync();
        // A second SendGrid connection of the same tenant (tenant level), with its own route key and event key.
        var (otherKey, otherPublic) = FakeSendGrid.NewEventKey();
        string otherRoute;
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var connections = _api.Services.GetRequiredService<ProviderConnectionService>();
            var created = Assert.IsType<ConnectionWriteResult.Ok>(await connections.CreateAsync(db, s.SendGrid.TenantId, null, ProviderKind.SendGrid,
                ProviderChannel.Email, SendGridTenant.ConfigFor(otherPublic), Ct));
            otherRoute = created.WebhookRouteKey!;
        }

        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "spamreport")), key: otherKey, routeKey: otherRoute));
        Assert.Empty(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal((DeliveryStatus.Sent, (string?)null), ((await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus,
            (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).ProviderFailureCode));

        // Its own connection's webhook applies it.
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "spamreport"))));
        Assert.Single(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
    }

    // ---------------------------------------------------------------- the send path's proofs

    [Fact]
    public async Task Events_before_the_outcome_are_pending_then_applied()
    {
        var s = await SeedAsync(DeliveryStatus.Sending, withProviderId: false);

        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "processed"), Event(s, "delivered"))));
        var pending = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sending, (DeliveryStatus?)DeliveryStatus.Delivered, s.XMessageId),
            (pending.DeliveryStatus, pending.PendingProviderStatus, pending.PendingProviderMessageId));
        Assert.Equal(0, await EmailUnitsAsync(s.SendGrid.TenantId));
    }

    /// <summary>Fix round 1 (M3): for email a pending Failed (a bounce) is final; a later delivered event never turns it into Delivered.</summary>
    [Fact]
    public async Task Pending_bounce_is_not_replaced_by_delivered()
    {
        var s = await SeedAsync(DeliveryStatus.Sending, withProviderId: false);
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "bounce", type: "bounce"))));
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "delivered"))));
        var pending = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Sending, (DeliveryStatus?)DeliveryStatus.Failed, "bounce"),
            (pending.DeliveryStatus, pending.PendingProviderStatus, pending.PendingProviderErrorCode));

        // And once Failed after Sent, a later delivered changes nothing either.
        var sent = await SeedAsync();
        await AssertOkAsync(await PostAsync(sent.SendGrid, Batch(Event(sent, "bounce"))));
        await AssertOkAsync(await PostAsync(sent.SendGrid, Batch(Event(sent, "delivered"))));
        var after = await MessageAsync(sent.SendGrid.TenantId, sent.MessageId);
        Assert.Equal((DeliveryStatus.Failed, "bounce"), (after.DeliveryStatus, after.ProviderFailureCode));
    }

    [Fact]
    public async Task Event_for_message_the_reaper_failed_marks_sent_once()
    {
        // The reaper gave up on an unknown outcome (SendGrid's lookup is always Unknown): Failed with no provider id.
        var s = await SeedAsync(DeliveryStatus.Failed, withProviderId: false);

        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "delivered"))));
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "processed"))));

        var message = await MessageAsync(s.SendGrid.TenantId, s.MessageId);
        Assert.Equal((DeliveryStatus.Delivered, s.XMessageId), (message.DeliveryStatus, message.ProviderMessageId));
        // Metered exactly once (email: one unit), at the late Sent transition.
        Assert.Equal(1, await EmailUnitsAsync(s.SendGrid.TenantId));
        await using var db = TenantScope.Create(Sql, s.SendGrid.TenantId);
        Assert.True(await db.Set<Activity>().AnyAsync(a => a.Outcome == DeliveryCallbackService.ConfirmedLateOutcome && a.CustomerId == s.CustomerId));
    }

    // ---------------------------------------------------------------- verification and rate limits

    [Fact]
    public async Task Unknown_key_bad_signature_and_replay_are_404()
    {
        var s = await SeedAsync();
        var limiter = _api.Services.GetRequiredService<IRateLimiter>();
        var keys = _api.Services.GetRequiredService<RedisKeys>();
        var ipKey = keys.Global("rl:intake:sms:ip:unknown");
        var before = (await limiter.PeekAsync(ipKey, IpLimit, Ct)).Remaining;
        var json = Batch(Event(s, "spamreport"));

        // A well-formed key that was never issued, and a malformed one: 404, counted against the client IP.
        var unknown = await PostAsync(s.SendGrid, json, routeKey: "AAAAAAAAAAAAAAAAAAAAAA");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, routeKey: "short")).StatusCode);

        // The real key with a wrong key's signature: the same 404 body, counted against the route key only.
        var badSignature = await PostAsync(s.SendGrid, json, key: FakeSendGrid.NewEventKey().Key);
        Assert.Equal(HttpStatusCode.NotFound, badSignature.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync() is var a && a.Length > 0 ? Problem(a) : "",
            await badSignature.Content.ReadAsStringAsync() is var b && b.Length > 0 ? Problem(b) : "");
        // Replayed: correctly signed, but the timestamp is 6 minutes old.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, age: TimeSpan.FromMinutes(6))).StatusCode);
        // Unsigned; a garbled signature; not JSON; a Twilio route key's provider mismatch is covered by the unknown-key path.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, signed: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, signature: "AAAA")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, contentType: "application/x-www-form-urlencoded")).StatusCode);
        // Signed over different bytes (whitespace added after signing): the raw body is what counts.
        var signedOther = FakeSendGrid.Sign(s.SendGrid.EventKey, FakeSendGrid.Timestamp(_api.Time.GetUtcNow()), Encoding.UTF8.GetBytes(json + " "));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, json, signature: signedOther)).StatusCode);

        Assert.Equal(before - 2, (await limiter.PeekAsync(ipKey, IpLimit, Ct)).Remaining);
        Assert.Equal(RouteLimit - 6, (await limiter.PeekAsync(Endpoints.RouteKeyFailureBucket(keys, s.SendGrid.RouteKey), RouteLimit, Ct)).Remaining);
        Assert.Empty(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal(0, await ReceiptsAsync(s.SendGrid.TenantId));

        // Correctly signed now: applied, and a verified request is never counted.
        await AssertOkAsync(await PostAsync(s.SendGrid, json));
        Assert.Single(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
        Assert.Equal(RouteLimit - 6, (await limiter.PeekAsync(Endpoints.RouteKeyFailureBucket(keys, s.SendGrid.RouteKey), RouteLimit, Ct)).Remaining);
    }

    /// <summary>Fix round 1 (M5): an oversize batch on a valid key keeps its 413 and leaves a Warning naming the tenant and connection.</summary>
    [Fact]
    public async Task Oversize_batch_on_valid_key_is_logged()
    {
        var s = await SeedAsync();
        var big = "[" + string.Join(",", Enumerable.Repeat("{\"event\":\"open\"}", Endpoints.MaxSendGridBodyBytes / 16 + 10)) + "]";
        Assert.True(big.Length > Endpoints.MaxSendGridBodyBytes);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PostAsync(s.SendGrid, big)).StatusCode);
        Assert.Contains(_api.Logs.Entries, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && l.AllText.Contains("body refused", StringComparison.Ordinal)
            && l.AllText.Contains(s.SendGrid.TenantId.ToString(), StringComparison.Ordinal)
            && l.AllText.Contains(s.SendGrid.ConnectionId.ToString(), StringComparison.Ordinal));
    }

    private static string Problem(string body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var v) ? v.ToString() : null;
        return $"{Text("type")}|{Text("title")}|{Text("detail")}";
    }

    [Fact]
    public async Task Verified_events_are_never_rate_limited()
    {
        var s = await SeedAsync();
        var limiter = _api.Services.GetRequiredService<IRateLimiter>();
        var keys = _api.Services.GetRequiredService<RedisKeys>();
        var ipKey = keys.Global("rl:intake:sms:ip:unknown");
        for (var i = 0; i < IpLimit; i++)
            await limiter.HitAsync(ipKey, IpLimit, TimeSpan.FromMinutes(1), Ct);
        for (var i = 0; i < RouteLimit; i++)
            await limiter.HitAsync(Endpoints.RouteKeyFailureBucket(keys, s.SendGrid.RouteKey), RouteLimit, TimeSpan.FromMinutes(1), Ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(s.SendGrid, Batch(Event(s, "delivered")), routeKey: "AAAAAAAAAAAAAAAAAAAAAA")).StatusCode);
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "delivered"))));
        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);
    }

    [Fact]
    public async Task Rotated_event_key_accepted_within_24h()
    {
        var s = await SeedAsync();
        var (newKey, newPublic) = FakeSendGrid.NewEventKey();
        var oldPublic = s.SendGrid.Config.GetProperty("eventWebhookPublicKey").GetString()!;
        var now = _api.Time.GetUtcNow().UtcDateTime;

        await s.SendGrid.SetConfigAsync(Sql, SendGridTenant.ConfigFor(newPublic, oldPublic, now.AddHours(-1)));
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "processed")), key: s.SendGrid.EventKey));
        await AssertOkAsync(await PostAsync(s.SendGrid, Batch(Event(s, "delivered")), key: newKey));
        Assert.Equal(DeliveryStatus.Delivered, (await MessageAsync(s.SendGrid.TenantId, s.MessageId)).DeliveryStatus);

        // More than 24 h after the rotation the old key is refused.
        await s.SendGrid.SetConfigAsync(Sql, SendGridTenant.ConfigFor(newPublic, oldPublic, now.AddHours(-25)));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(s.SendGrid, Batch(Event(s, "spamreport")), key: s.SendGrid.EventKey)).StatusCode);
        Assert.Empty(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
    }

    [Fact]
    public async Task Impersonation_header_on_events_is_404()
    {
        var s = await SeedAsync();
        var response = await PostAsync(s.SendGrid, Batch(Event(s, "spamreport")),
            configure: r => r.Headers.TryAddWithoutValidation(TenantResolutionMiddleware.ImpersonationHeader, s.SendGrid.TenantId.ToString()));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await OptOutsAsync(s.SendGrid.TenantId, s.Email));
    }

    // ---------------------------------------------------------------- suppression sync (spec 7.4)

    [Fact]
    public async Task OptIn_clears_unsubscribe_and_bounce_never_spam()
    {
        var s = await SeedAsync();
        var customers = new CustomerService(TimeProvider.System);

        // A Written opt-in (customer-given, with evidence) commits with an outbox event carrying the consent id only.
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            var recorded = await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Written, "web-form", "form:42", ConsentCapturedBy.Dealer, token), Ct);
            consentId = recorded.Id!.Value;
        }

        // Other opt-ins never ask for a sync: verbal, and a third party's.
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
        {
            await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Verbal, "showroom", null, ConsentCapturedBy.Dealer, token), Ct);
            await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, s.CustomerId, ContactChannel.Email, s.Email,
                ConsentStatus.OptIn, ConsentBasis.Written, "lead:Fake", "lead:1", ConsentCapturedBy.ThirdPartyLead, token), Ct);
        }

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.SendGrid.TenantId))
        {
            var rows = await Db.QueryAsync(admin, "SELECT PayloadJson, RooftopId FROM platform.OutboxMessage WHERE TenantId = @t AND RoutingKey = @k",
                ("@t", s.SendGrid.TenantId), ("@k", CrmEvents.EmailSuppressionSync));
            var row = Assert.Single(rows);
            var payload = (string)row[0]!;
            Assert.Equal(consentId, JsonDocument.Parse(payload).RootElement.GetProperty("consentId").GetGuid());
            Assert.DoesNotContain("@", payload, StringComparison.Ordinal);
        }

        // The consumer: DELETE from the subuser's unsubscribes and bounces, on-behalf-of the subuser with the platform parent key.
        var fake = new FakeSendGrid();
        await HandleAsync(s, fake, consentId);
        var escaped = Uri.EscapeDataString(s.Email);
        Assert.Equal(
            [$"DELETE https://api.sendgrid.com/v3/asm/suppressions/global/{escaped}", $"DELETE https://api.sendgrid.com/v3/suppression/bounces/{escaped}"],
            fake.Requests.Select(r => $"{r.Method} {r.Uri.AbsoluteUri}").ToList());
        Assert.All(fake.Requests, r =>
        {
            Assert.Equal("Bearer " + ApiFactory.SendGridParentApiKey, r.Authorization);
            Assert.Equal(FakeSendGrid.Subuser, r.OnBehalfOf);
        });
        // Never the spam report list: that address stays dropped.
        Assert.DoesNotContain(fake.Requests, r => r.Uri.AbsoluteUri.Contains("spam", StringComparison.OrdinalIgnoreCase));

        // Not on a list (404) is done; a 5xx throws so the consumer host retries the event.
        await HandleAsync(s, new FakeSendGrid { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) }, consentId);
        await Assert.ThrowsAnyAsync<Exception>(() => HandleAsync(s, new FakeSendGrid { Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) }, consentId));

        // Opted out again before the consumer ran: nothing is cleared.
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
            await new RevocationService(customers, new NullSettings(), new NoOpEnrollmentStopper(), TimeProvider.System, NullLogger<RevocationService>.Instance)
                .StaffOptOutAsync(db, s.CustomerId, ContactChannel.Email, s.Email, Ct);
        var late = new FakeSendGrid();
        await HandleAsync(s, late, consentId);
        Assert.Empty(late.Requests);
    }

    [Fact]
    public async Task Suppression_sync_through_the_real_client_factory_logs_no_address()
    {
        // Final fix wave (F3): the provider named clients log nothing of their requests. IHttpClientFactory's default handlers log each request
        // URI at Information, and the suppression DELETE carries the customer's address in its path.
        var s = await SeedAsync();
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
            consentId = (await LeadTransaction.RunAsync(db, token => new CustomerService(TimeProvider.System).RecordConsentAsync(db, s.CustomerId, ContactChannel.Email,
                s.Email, ConsentStatus.OptIn, ConsentBasis.Written, "web-form", "form:43", ConsentCapturedBy.Dealer, token), Ct)).Id!.Value;
        var fake = new FakeSendGrid();
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace).AddProvider(logs));
        services.AddProviderHttpClients();
        // Only the primary handler is replaced (the fake answers); the factory's logging configuration is the production one.
        services.AddHttpClient(SendGridClient.ApiClientName).ConfigurePrimaryHttpMessageHandler(() => new NonDisposingHandler(fake));
        await using var sp = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MessagingProviders.SendGridParentApiKeyKey] = ApiFactory.SendGridParentApiKey }).Build();
        var sync = new SendGridSuppressionSync(sp.GetRequiredService<SendGridClient>(), _api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            configuration, NullLogger<SendGridSuppressionSync>.Instance);
        var handler = new EmailSuppressionSyncHandler(sync, NullLogger<EmailSuppressionSyncHandler>.Instance);
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.EmailSuppressionSync, CrmEvents.EmailSuppressionSync, s.SendGrid.TenantId, null, Guid.NewGuid(),
            DateTime.UtcNow, JsonSerializer.SerializeToElement(new EmailSuppressionSyncEvent(consentId), IntegrationEvent.JsonOptions));
        await using (var db = TenantScope.Create(Sql, s.SendGrid.TenantId))
            await handler.HandleAsync(e, db, Ct);

        Assert.Equal(2, fake.Requests.Count(r => r.Method == HttpMethod.Delete));
        var everything = string.Join("\n", logs.Entries.Select(x => x.AllText));
        Assert.DoesNotContain(s.Email, everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Uri.EscapeDataString(s.Email), everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(logs.Entries, x => x.Category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
    }

    /// <summary>Hands requests to a shared fake without letting the client factory dispose it.</summary>
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class NullSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string>(), [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task HandleAsync(Seeded s, FakeSendGrid fake, Guid consentId)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MessagingProviders.SendGridParentApiKeyKey] = ApiFactory.SendGridParentApiKey }).Build();
        var sync = new SendGridSuppressionSync(new SendGridClient(fake.Factory), _api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            configuration, NullLogger<SendGridSuppressionSync>.Instance);
        var handler = new EmailSuppressionSyncHandler(sync, NullLogger<EmailSuppressionSyncHandler>.Instance);
        Assert.Equal(("crm-email-suppression", "crm:" + CrmEvents.EmailSuppressionSync), (handler.Name, Assert.Single(handler.Bindings)));
        var e = new IntegrationEvent(Guid.NewGuid(), CrmEvents.EmailSuppressionSync, CrmEvents.EmailSuppressionSync, s.SendGrid.TenantId, null, Guid.NewGuid(),
            DateTime.UtcNow, JsonSerializer.SerializeToElement(new EmailSuppressionSyncEvent(consentId), IntegrationEvent.JsonOptions));
        await using var db = TenantScope.Create(Sql, s.SendGrid.TenantId);
        await handler.HandleAsync(e, db, Ct);
    }
}
