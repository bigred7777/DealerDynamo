using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 15: appointments (overlap, opportunity stage effects, status transitions) and their reminders.</summary>
[Collection("platform")]
public sealed class AppointmentTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string ValidationFailed = ErrorBase + "validation-failed";
    private const string NotFound = ErrorBase + "not-found";
    private const string Overlap = ErrorBase + "overlap";
    private const string InvalidStatus = ErrorBase + "invalid-status";
    private const string InvalidTransition = ErrorBase + "invalid-transition";
    private const string Forbidden = ErrorBase + "forbidden";
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly string[] Scheduler = ["lead.read", "appointment.write"];
    private static readonly string[] Desk = ["lead.read", "appointment.write", "lead.assign"];

    /// <summary>Tuesday 10 Dec 2030, 14:30 in New York (EST): far enough ahead that no real clock makes its reminder due during a run.</summary>
    private static readonly DateTime Start = new(2030, 12, 10, 19, 30, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings(IReadOnlyDictionary<string, string> values) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, values, [], new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public DateTime Now { get; set; } = DateTime.SpecifyKind(utc, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class NullSms : ISmsProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct) => Task.FromResult(new ProviderSendResult("s-" + Guid.NewGuid()));
    }

    private sealed class NullEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) => Task.FromResult(new ProviderSendResult("e-" + Guid.NewGuid()));
    }

    // ---------------------------------------------------------------- setup

    private sealed record Ctx(
        SignedInUser User, Guid TenantId, Guid A, Guid B, Guid Rep, Guid CustomerId, string Phone, string Email, string RooftopName,
        Dictionary<string, string> Settings);

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A tenant (zone Eastern) with crm sender addresses at rooftop A, a signed-in user holding <paramref name="permissions"/> at A, a rep
    /// holding <c>appointment.write</c> at A, and a customer with a primary phone and email. Settings go in before sign-in, so the API's
    /// settings cache loads them.
    /// </summary>
    private async Task<Ctx> SetupAsync(string[]? permissions = null, int? reminderHours = null)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Appt");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { [RooftopClock.SettingKey] = Eastern };
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = Eastern });
            if (reminderHours is { } hours)
            {
                db.Add(new TenantSetting { TenantId = tenantId, Key = AppointmentService.ReminderHoursKey, Value = hours.ToString(CultureInfo.InvariantCulture) });
                settings[AppointmentService.ReminderHoursKey] = hours.ToString(CultureInfo.InvariantCulture);
            }

            await db.SaveChangesAsync();
        }

        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? Scheduler, a);
        var rep = await UserAsync(tenantId, ["appointment.write"], a);
        var phone = FictionalPhone();
        var email = $"pat{Guid.NewGuid():N}@customer.example";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [email], [phone]);
        var rooftopName = await ReadAsync(tenantId, db => db.Set<Rooftop>().Where(r => r.Id == a).Select(r => r.Name).SingleAsync());
        return new Ctx(user, tenantId, a, b, rep, customerId, phone, email, rooftopName, settings);
    }

    private async Task<Guid> UserAsync(Guid tenantId, string[] permissions, params Guid[] rooftops)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new User { Id = id, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = "Rep", Status = UserStatus.Active });
            await db.SaveChangesAsync();
        }

        if (rooftops.Length > 0)
            await CrmTestData.GrantAsync(Sql, tenantId, id, permissions, rooftops);
        return id;
    }

    private async Task SmsOptInAsync(Ctx c)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        db.Add(new ContactConsent
        {
            TenantId = c.TenantId, CustomerId = c.CustomerId, Channel = ContactChannel.Sms, ContactPoint = c.Phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Basis = ConsentBasis.Verbal,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> OpportunityAsync(Ctx c, OpportunityStage stage, Guid? rooftopId = null)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var opp = new Opportunity { TenantId = c.TenantId, RooftopId = rooftopId ?? c.A, CustomerId = c.CustomerId, Stage = stage };
        db.Add(opp);
        await db.SaveChangesAsync();
        return opp.Id;
    }

    private Task<OpportunityStage> StageAsync(Ctx c, Guid opportunityId) =>
        ReadAsync(c.TenantId, db => db.Set<Opportunity>().Where(o => o.Id == opportunityId).Select(o => o.Stage).SingleAsync());

    private static Task<HttpResponseMessage> CreateAsync(
        Ctx c, DateTime start, DateTime? end = null, Guid? userId = null, string type = "Sales", bool? allowOverlap = null, Guid? customerId = null,
        Guid? rooftopId = null, SignedInUser? as_ = null) =>
        (as_ ?? c.User).Client.PostAsJsonAsync("/api/appointments", new
        {
            rooftopId = rooftopId ?? c.A, customerId = customerId ?? c.CustomerId, type, scheduledStart = start,
            scheduledEnd = end ?? start.AddHours(1), userId, notes = "Test drive", allowOverlap,
        });

    private static async Task<(Guid Id, string ETag)> CreateOkAsync(
        Ctx c, DateTime start, DateTime? end = null, Guid? userId = null, string type = "Sales", bool? allowOverlap = null)
    {
        var response = await CreateAsync(c, start, end, userId, type, allowOverlap);
        var body = await JsonAsync(response, HttpStatusCode.Created);
        return (body.GetProperty("id").GetGuid(), response.Headers.ETag!.Tag);
    }

    private static Task<HttpResponseMessage> PatchAsync(Ctx c, Guid id, object body, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/appointments/{id}") { Content = JsonContent.Create(body) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return c.User.Client.SendAsync(request);
    }

    private static async Task<string> ETagAsync(Ctx c, Guid id)
    {
        var response = await c.User.Client.GetAsync($"/api/appointments/{id}");
        await JsonAsync(response, HttpStatusCode.OK);
        return response.Headers.ETag!.Tag;
    }

    /// <summary>
    /// POST …/status. If-Match: <paramref name="etag"/> when given; otherwise the current ETag read by <c>c.User</c> (a dummy one when that
    /// read is 404); none at all when <paramref name="sendETag"/> is false.
    /// </summary>
    private static async Task<HttpResponseMessage> StatusAsync(
        Ctx c, Guid id, string status, SignedInUser? as_ = null, string? etag = null, bool sendETag = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/appointments/{id}/status") { Content = JsonContent.Create(new { status }) };
        if (sendETag)
        {
            if (etag is null)
            {
                var current = await c.User.Client.GetAsync($"/api/appointments/{id}");
                etag = current.IsSuccessStatusCode ? current.Headers.ETag!.Tag : DummyETag;
            }

            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await (as_ ?? c.User).Client.SendAsync(request);
    }

    private const string DummyETag = "\"AAAAAAAAB9E=\"";

    private Task<Appointment> AppointmentAsync(Ctx c, Guid id) =>
        ReadAsync(c.TenantId, db => db.Set<Appointment>().AsNoTracking().SingleAsync(a => a.Id == id));

    private async Task<List<DateTime>> JobsAsync(Ctx c, Guid appointmentId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", c.TenantId), ("@k", CrmEvents.AppointmentReminderJob), ("@r", appointmentId)))
        .Select(r => (DateTime)r[0]!).ToList();

    private Task<List<Message>> OutboundAsync(Ctx c) =>
        ReadAsync(c.TenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Outbound).OrderBy(m => m.CreatedAt).ToListAsync());

    private async Task<List<JsonElement>> OutboxAsync(Guid tenantId, string routingKey)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await db.Set<OutboxMessage>().AsNoTracking().Where(m => m.RoutingKey == routingKey).OrderBy(m => m.CreatedAt)
                .Select(m => m.PayloadJson).ToListAsync())
            .Select(p => JsonDocument.Parse(p).RootElement.Clone()).ToList();
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    /// <summary>Runs the reminder job as SchedulerHost does (one transaction: handler, save, commit), at <paramref name="now"/>.</summary>
    private async Task RunReminderAsync(Ctx c, Guid appointmentId, DateTime now)
    {
        var time = new FixedTime(now);
        var settings = new FakeSettings(c.Settings);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail());
        var handler = new AppointmentReminderJobHandler(messages, settings, time, NullLogger<AppointmentReminderJobHandler>.Instance);
        Assert.Equal(CrmEvents.AppointmentReminderJob, handler.Kind);
        await using var db = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, handler.Kind, appointmentId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        await tx.CommitAsync(Ct);
    }

    private async Task<Guid> LeadAsync(Ctx c)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var source = new LeadSource { TenantId = c.TenantId, Name = "S" + Guid.NewGuid().ToString("N")[..8], Category = LeadSourceCategory.Internet };
        db.Add(source);
        var lead = new Lead
        {
            TenantId = c.TenantId, RooftopId = c.A, CustomerId = c.CustomerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = DateTime.UtcNow.AddMinutes(-20),
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, lead.Id, Start, Ct);
        return lead.Id;
    }

    private string BuiltIn(Ctx c, string start) => $"Reminder: your appointment at {c.RooftopName} is {start}.";

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    // ---------------------------------------------------------------- brief tests

    [Fact]
    public async Task Overlap_409_and_override_needs_lead_assign()
    {
        var c = await SetupAsync();
        var first = await CreateOkAsync(c, Start, Start.AddHours(1), c.Rep);
        var payload = Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.AppointmentScheduled));
        Assert.Equal((first.Id, c.A, c.Rep), (payload.GetProperty("appointmentId").GetGuid(), payload.GetProperty("rooftopId").GetGuid(),
            payload.GetProperty("userId").GetGuid()));

        // Overlapping the same rep's slot: 409; a different user (or none) is fine; back-to-back ([start, end)) is fine.
        await ProblemAsync(await CreateAsync(c, Start.AddMinutes(30), Start.AddMinutes(90), c.Rep), HttpStatusCode.Conflict, Overlap);
        await ProblemAsync(await CreateAsync(c, Start.AddMinutes(-30), Start.AddMinutes(1), c.Rep), HttpStatusCode.Conflict, Overlap);
        await CreateOkAsync(c, Start.AddMinutes(30), Start.AddMinutes(90));
        await CreateOkAsync(c, Start.AddMinutes(30), Start.AddMinutes(90), await UserAsync(c.TenantId, ["appointment.write"], c.A));
        await CreateOkAsync(c, Start.AddHours(1), Start.AddHours(2), c.Rep);
        await CreateOkAsync(c, Start.AddHours(-1), Start, c.Rep);

        // allowOverlap without lead.assign: 403, nothing written.
        await ProblemAsync(await CreateAsync(c, Start.AddMinutes(30), Start.AddMinutes(90), c.Rep, allowOverlap: true), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(5, await ReadAsync(c.TenantId, db => db.Set<Appointment>().CountAsync()));

        // With lead.assign at the rooftop (a manager), the override books the overlapping slot.
        var manager = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, manager.UserId, Desk, c.A);
        await JsonAsync(await CreateAsync(c, Start.AddMinutes(30), Start.AddMinutes(90), c.Rep, allowOverlap: true, as_: manager), HttpStatusCode.Created);

        // A cancelled appointment no longer blocks its slot (the overridden one, 30-90 minutes, still does).
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, first.Id, "Cancelled")).StatusCode);
        await ProblemAsync(await CreateAsync(c, Start.AddMinutes(40), Start.AddMinutes(50), c.Rep), HttpStatusCode.Conflict, Overlap);
        await CreateOkAsync(c, Start, Start.AddMinutes(30), c.Rep);
    }

    [Fact]
    public async Task Reminder_scheduled_and_sent()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        var (id, _) = await CreateOkAsync(c, Start, userId: c.Rep);
        var due = Start.AddHours(-24);
        Assert.Equal([due], await JobsAsync(c, id));
        Assert.Equal(due, (await AppointmentAsync(c, id)).ReminderDueAt);

        // Early (the scheduler claims by the database clock): nothing sent, the job is put back at its due time.
        await RunReminderAsync(c, id, due.AddSeconds(-5));
        Assert.Empty(await OutboundAsync(c));
        Assert.Equal([due], await JobsAsync(c, id));

        // At the due time: one transactional SMS to the primary number, start in rooftop-local time.
        await RunReminderAsync(c, id, due);
        var message = Assert.Single(await OutboundAsync(c));
        Assert.Equal((MessagePurpose.Transactional, DeliveryStatus.Queued, c.Phone), (message.Purpose, message.DeliveryStatus, message.ToAddress));
        Assert.Equal(BuiltIn(c, "Tue, Dec 10 at 2:30 PM"), message.Body);
        Assert.Equal(due, (await AppointmentAsync(c, id)).ReminderSentAt);
        Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.MessageQueued));
    }

    [Fact]
    public async Task Reschedule_moves_reminder()
    {
        var c = await SetupAsync(reminderHours: 48);
        var (id, etag) = await CreateOkAsync(c, Start, userId: c.Rep);
        Assert.Equal([Start.AddHours(-48)], await JobsAsync(c, id));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Appointment>().Where(a => a.Id == id).ExecuteUpdateAsync(u => u.SetProperty(a => a.ReminderSentAt, Start.AddHours(-48)));

        // If-Match is required and must be current.
        var later = Start.AddDays(2);
        await ProblemAsync(await PatchAsync(c, id, new { scheduledStart = later, scheduledEnd = later.AddHours(1) }, null),
            HttpStatusCode.PreconditionRequired, ErrorBase + "precondition-required");
        await ProblemAsync(await PatchAsync(c, id, new { scheduledStart = later, scheduledEnd = later.AddHours(1) }, etag),
            HttpStatusCode.PreconditionFailed, ErrorBase + "precondition-failed"); // the direct update above changed the row version
        etag = await ETagAsync(c, id);

        var moved = await PatchAsync(c, id, new { scheduledStart = later, scheduledEnd = later.AddHours(1) }, etag);
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        Assert.NotEqual(etag, moved.Headers.ETag!.Tag);
        var row = await AppointmentAsync(c, id);
        Assert.Equal((later, later.AddHours(1), later.AddHours(-48), (DateTime?)null), (row.ScheduledStart, row.ScheduledEnd, row.ReminderDueAt, row.ReminderSentAt));
        Assert.Equal([later.AddHours(-48)], await JobsAsync(c, id));
        var changed = Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.AppointmentChanged));
        Assert.Equal(id, changed.GetProperty("appointmentId").GetGuid());

        // Moved so close that the reminder time has passed: the job is cancelled.
        var soon = _api.Time.GetUtcNow().UtcDateTime.AddHours(3);
        Assert.Equal(HttpStatusCode.NoContent, (await PatchAsync(c, id, new { scheduledStart = soon, scheduledEnd = soon.AddHours(1) }, moved.Headers.ETag!.Tag)).StatusCode);
        Assert.Empty(await JobsAsync(c, id));
        Assert.Null((await AppointmentAsync(c, id)).ReminderDueAt);
    }

    [Fact]
    public async Task Cancel_cancels_reminder()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        var (id, _) = await CreateOkAsync(c, Start, userId: c.Rep);
        Assert.Single(await JobsAsync(c, id));

        var cancelled = await StatusAsync(c, id, "Cancelled");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        Assert.Empty(await JobsAsync(c, id));
        Assert.Equal(AppointmentStatus.Cancelled, (await AppointmentAsync(c, id)).Status);
        Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.AppointmentChanged));

        // A stale run of the job (claimed before the cancel) sends nothing.
        await RunReminderAsync(c, id, Start.AddHours(-24));
        Assert.Empty(await OutboundAsync(c));

        // Cancelled is final.
        await ProblemAsync(await StatusAsync(c, id, "Confirmed"), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await PatchAsync(c, id, new { notes = "x" }, await ETagAsync(c, id)), HttpStatusCode.Conflict, InvalidStatus);
    }

    [Fact]
    public async Task Reminder_falls_back_to_email_without_sms_optin()
    {
        var c = await SetupAsync();
        var (id, _) = await CreateOkAsync(c, Start, type: "Service");
        await RunReminderAsync(c, id, Start.AddHours(-24));

        var message = Assert.Single(await OutboundAsync(c));
        Assert.Equal((MessagePurpose.Transactional, c.Email), (message.Purpose, message.ToAddress));
        Assert.Equal(BuiltIn(c, "Tue, Dec 10 at 2:30 PM"), message.Body);
        Assert.Equal(AppointmentReminderJobHandler.EmailSubject, message.Subject);
        var conversation = await ReadAsync(c.TenantId, db => db.Set<Conversation>().SingleAsync(x => x.Id == message.ConversationId));
        Assert.Equal(ContactChannel.Email, conversation.Channel);

        // Neither channel allowed (email opted out too): nothing is sent, and nothing is marked sent.
        var (other, _) = await CreateOkAsync(c, Start.AddDays(1), type: "Service");
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = c.TenantId, CustomerId = c.CustomerId, Channel = ContactChannel.Email, ContactPoint = c.Email, Status = ConsentStatus.OptOut,
                Source = "test", CapturedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), Basis = ConsentBasis.Verbal,
            });
            await db.SaveChangesAsync();
        }

        await RunReminderAsync(c, other, Start.AddDays(1).AddHours(-24));
        Assert.Single(await OutboundAsync(c));
        Assert.Null((await AppointmentAsync(c, other)).ReminderSentAt);
    }

    [Fact]
    public async Task Reminder_in_past_is_skipped()
    {
        var c = await SetupAsync();
        var soon = _api.Time.GetUtcNow().UtcDateTime.AddHours(10);
        var (id, _) = await CreateOkAsync(c, soon, userId: c.Rep);
        Assert.Empty(await JobsAsync(c, id));
        var row = await AppointmentAsync(c, id);
        Assert.Equal((AppointmentStatus.Scheduled, (DateTime?)null), (row.Status, row.ReminderDueAt));

        // Even if a job ran for it, there is no reminder to send.
        await SmsOptInAsync(c);
        await RunReminderAsync(c, id, soon.AddHours(-1));
        Assert.Empty(await OutboundAsync(c));
    }

    [Fact]
    public async Task Sales_appointment_advances_opportunity()
    {
        var c = await SetupAsync();
        var opp = await OpportunityAsync(c, OpportunityStage.Contacted);
        await CreateOkAsync(c, Start);
        Assert.Equal(OpportunityStage.AppointmentSet, await StageAsync(c, opp));
        var moved = Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.OpportunityStatusChanged));
        Assert.Equal((opp, "Contacted", "AppointmentSet"),
            (moved.GetProperty("opportunityId").GetGuid(), moved.GetProperty("from").GetString(), moved.GetProperty("to").GetString()));

        // Never backwards; a Service appointment does not move it; another rooftop's opportunity is not touched.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Opportunity>().Where(o => o.Id == opp).ExecuteUpdateAsync(u => u.SetProperty(o => o.Stage, OpportunityStage.Demo));
        await CreateOkAsync(c, Start.AddDays(1));
        Assert.Equal(OpportunityStage.Demo, await StageAsync(c, opp));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Opportunity>().Where(o => o.Id == opp).ExecuteUpdateAsync(u => u.SetProperty(o => o.Stage, OpportunityStage.New));
        await CreateOkAsync(c, Start.AddDays(2), type: "Service");
        Assert.Equal(OpportunityStage.New, await StageAsync(c, opp));
        var elsewhere = await OpportunityAsync(c, OpportunityStage.New, c.B);
        var atB = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, atB.UserId, Scheduler, c.B);
        await JsonAsync(await CreateAsync(c, Start.AddDays(3), rooftopId: c.B, as_: atB), HttpStatusCode.Created);
        Assert.Equal(OpportunityStage.AppointmentSet, await StageAsync(c, elsewhere));
        Assert.Equal(OpportunityStage.New, await StageAsync(c, opp));

        // No open opportunity: none is created.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Opportunity>().ExecuteUpdateAsync(u => u.SetProperty(o => o.Stage, OpportunityStage.Lost).SetProperty(o => o.LostReason, "gone")
                .SetProperty(o => o.ClosedAt, DateTime.UtcNow));
        await CreateOkAsync(c, Start.AddDays(4));
        Assert.Equal(2, await ReadAsync(c.TenantId, db => db.Set<Opportunity>().CountAsync()));
    }

    [Fact]
    public async Task Showed_advances_opportunity()
    {
        var c = await SetupAsync();
        var (id, _) = await CreateOkAsync(c, Start, type: "Service"); // created first: no stage change on create
        var opp = await OpportunityAsync(c, OpportunityStage.AppointmentSet);

        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, id, "Confirmed")).StatusCode);
        Assert.Equal(OpportunityStage.AppointmentSet, await StageAsync(c, opp));
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, id, "Showed")).StatusCode);
        Assert.Equal(OpportunityStage.Showed, await StageAsync(c, opp));
        Assert.Equal(AppointmentStatus.Showed, (await AppointmentAsync(c, id)).Status);
        Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.OpportunityStatusChanged));
        Assert.Empty(await JobsAsync(c, id)); // nothing left to remind

        // Already past Showed: stays.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Opportunity>().Where(o => o.Id == opp).ExecuteUpdateAsync(u => u.SetProperty(o => o.Stage, OpportunityStage.WriteUp));
        var (second, _) = await CreateOkAsync(c, Start.AddDays(1), type: "Service");
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, second, "Showed")).StatusCode);
        Assert.Equal(OpportunityStage.WriteUp, await StageAsync(c, opp));
        Assert.Single(await OutboxAsync(c.TenantId, CrmEvents.OpportunityStatusChanged));
        await ProblemAsync(await StatusAsync(c, second, "NoShow"), HttpStatusCode.Conflict, InvalidTransition);
    }

    // ---------------------------------------------------------------- rulings

    /// <summary>Ruling 1: two parallel creates for the same rep and overlapping slot: exactly one 201 and one 409.</summary>
    [Fact]
    public async Task Concurrent_creates_for_same_slot_one_wins()
    {
        var c = await SetupAsync();
        for (var round = 0; round < 3; round++)
        {
            var at = Start.AddDays(round);
            var responses = await Task.WhenAll(
                CreateAsync(c, at, at.AddHours(1), c.Rep),
                CreateAsync(c, at.AddMinutes(15), at.AddMinutes(75), c.Rep));
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        }

        Assert.Equal(3, await ReadAsync(c.TenantId, db => db.Set<Appointment>().CountAsync(a => a.UserId == c.Rep)));
    }

    /// <summary>Ruling 2 and 3: the assigned user, the customer, the type, the times and the rooftop are checked.</summary>
    [Fact]
    public async Task Create_validates_user_customer_type_and_times()
    {
        var c = await SetupAsync();
        var noPermission = await UserAsync(c.TenantId, ["lead.write"], c.A);
        var otherRooftop = await UserAsync(c.TenantId, ["appointment.write"], c.B);
        var disabled = await UserAsync(c.TenantId, ["appointment.write"], c.A);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<User>().Where(u => u.Id == disabled).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, UserStatus.Disabled));

        foreach (var user in new[] { noPermission, otherRooftop, disabled, Guid.NewGuid() })
        {
            var problem = await ProblemAsync(await CreateAsync(c, Start, userId: user), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("userId", out _));
        }

        await ProblemAsync(await CreateAsync(c, Start, customerId: Guid.NewGuid()), HttpStatusCode.NotFound, NotFound);
        var badType = await ProblemAsync(await CreateAsync(c, Start, type: "Haircut"), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(badType.GetProperty("errors").TryGetProperty("type", out _));
        await ProblemAsync(await CreateAsync(c, Start, Start), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await CreateAsync(c, Start, Start.AddMinutes(-1)), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await CreateAsync(c, Start, Start.AddHours(8).AddMinutes(1)), HttpStatusCode.BadRequest, ValidationFailed);
        await CreateOkAsync(c, Start, Start.AddHours(8));
        await ProblemAsync(await CreateAsync(c, Start, rooftopId: c.B), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(1, await ReadAsync(c.TenantId, db => db.Set<Appointment>().CountAsync()));

        // Listing (lead.read), scoped to the caller's rooftops.
        var list = await JsonAsync(await c.User.Client.GetAsync(
            $"/api/appointments?rooftopId={c.A}&from={Start.AddHours(-1):O}&to={Start.AddHours(1):O}"), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        await ProblemAsync(await c.User.Client.GetAsync($"/api/appointments?rooftopId={c.B}"), HttpStatusCode.NotFound, NotFound);
    }

    /// <summary>Ruling 5: PATCH re-runs validation and overlap; finished appointments are 409 invalid-status; status needs appointment.write.</summary>
    [Fact]
    public async Task Patch_revalidates_and_status_changes_enqueue_changed()
    {
        var c = await SetupAsync();
        var (first, _) = await CreateOkAsync(c, Start, userId: c.Rep);
        var (second, secondTag) = await CreateOkAsync(c, Start.AddHours(2), userId: c.Rep);

        await ProblemAsync(await PatchAsync(c, second, new { scheduledStart = Start.AddMinutes(30), scheduledEnd = Start.AddMinutes(150) }, secondTag),
            HttpStatusCode.Conflict, Overlap);
        await ProblemAsync(await PatchAsync(c, second, new { scheduledEnd = Start.AddHours(1) }, secondTag), HttpStatusCode.BadRequest, ValidationFailed);
        var noPermission = await UserAsync(c.TenantId, ["lead.write"], c.A);
        await ProblemAsync(await PatchAsync(c, second, new { userId = noPermission }, secondTag), HttpStatusCode.BadRequest, ValidationFailed);
        // Moving a different user's appointment into the slot is fine (the overlap is per user).
        var other = await UserAsync(c.TenantId, ["appointment.write"], c.A);
        Assert.Equal(HttpStatusCode.NoContent,
            (await PatchAsync(c, second, new { userId = other, scheduledStart = Start.AddMinutes(30), scheduledEnd = Start.AddMinutes(90) }, secondTag)).StatusCode);
        Assert.Equal((other, Start.AddMinutes(30)), ((await AppointmentAsync(c, second)).UserId!.Value, (await AppointmentAsync(c, second)).ScheduledStart));

        // Every status change enqueues crm.appointment.changed (plus the one PATCH above).
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, first, "Confirmed")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, first, "NoShow")).StatusCode);
        Assert.Equal(3, (await OutboxAsync(c.TenantId, CrmEvents.AppointmentChanged)).Count);
        await ProblemAsync(await PatchAsync(c, first, new { notes = "late" }, await ETagAsync(c, first)), HttpStatusCode.Conflict, InvalidStatus);
        await ProblemAsync(await StatusAsync(c, first, "Showed"), HttpStatusCode.Conflict, InvalidTransition);
        await ProblemAsync(await StatusAsync(c, second, "Bogus"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await StatusAsync(c, Guid.NewGuid(), "Confirmed"), HttpStatusCode.NotFound, NotFound);

        // A reader without appointment.write cannot change status.
        var reader = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, reader.UserId, ["lead.read"], c.A);
        await ProblemAsync(await StatusAsync(c, second, "Confirmed", reader), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(AppointmentStatus.Scheduled, (await AppointmentAsync(c, second)).Status);
    }

    /// <summary>Ruling 6: a job that runs twice (lease expiry) sends once; rescheduling clears the mark so the new time is reminded.</summary>
    [Fact]
    public async Task Reminder_is_sent_once()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        var (id, _) = await CreateOkAsync(c, Start);
        await RunReminderAsync(c, id, Start.AddHours(-24));
        await RunReminderAsync(c, id, Start.AddHours(-23));
        Assert.Single(await OutboundAsync(c));

        var later = Start.AddDays(7);
        Assert.Equal(HttpStatusCode.NoContent, (await PatchAsync(c, id, new { scheduledStart = later, scheduledEnd = later.AddHours(1) }, await ETagAsync(c, id))).StatusCode);
        await RunReminderAsync(c, id, later.AddHours(-24));
        Assert.Equal(2, (await OutboundAsync(c)).Count);
        Assert.Equal("Reminder: your appointment at " + c.RooftopName + " is Tue, Dec 17 at 2:30 PM.", (await OutboundAsync(c))[1].Body);
    }

    private sealed class CountingSms : ISmsProvider
    {
        public int Calls;

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProviderSendResult("s-" + Guid.NewGuid()));
        }
    }

    [Fact]
    public async Task Reminder_due_while_suspended_is_failed_and_never_sent_later()
    {
        // Final review C1: the reminder's text is queued, then failed by the sending gate (tenant-inactive) without a provider call, and it is
        // not sent after reactivation.
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        var (id, _) = await CreateOkAsync(c, Start, userId: c.Rep);
        var due = Start.AddHours(-24);
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);

        await RunReminderAsync(c, id, due);
        var message = Assert.Single(await OutboundAsync(c));
        var sms = new CountingSms();
        var messages = CrmTestData.Messages(new FakeSettings(c.Settings), new FixedTime(due), sms, new NullEmail());
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(SendOutcome.Failed, await messages.SendQueuedAsync(db, message.Id, Ct));
        Assert.Equal(DeliveryStatus.Failed, Assert.Single(await OutboundAsync(c)).DeliveryStatus);
        Assert.True(await ReadAsync(c.TenantId, db => db.Set<Activity>().AnyAsync(a => a.Outcome == MessageService.FailedOutcome
            && a.Body!.Contains(DealerPlatform.Crm.Messaging.Providers.SendGateReasons.TenantInactive))));
        Assert.Equal(0, sms.Calls);
        // PINNED (current behaviour, final review C1; the guide says so): the appointment records the reminder as sent although nothing went
        // out, because the reminder job marks it when the text is queued, before the send fails.
        Assert.Equal(due, (await AppointmentAsync(c, id)).ReminderSentAt);

        // Reactivated: not sent later (the job run again sends nothing more; the failed text stays failed).
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        await RunReminderAsync(c, id, due.AddHours(1));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await messages.SendQueuedAsync(db, message.Id, Ct);
        Assert.Equal(DeliveryStatus.Failed, Assert.Single(await OutboundAsync(c)).DeliveryStatus);
        Assert.Equal(0, sms.Calls);
    }

    /// <summary>Ruling 6: SMS blocked only by quiet hours is deferred to the allowed time, never sent by email instead.</summary>
    [Fact]
    public async Task Reminder_in_quiet_hours_is_deferred_not_emailed()
    {
        // 09:00 EST start, 10 h before = 23:00 EST the night before: quiet hours.
        var c = await SetupAsync(reminderHours: 10);
        await SmsOptInAsync(c);
        var start = new DateTime(2030, 12, 10, 14, 0, 0, DateTimeKind.Utc);
        var (id, _) = await CreateOkAsync(c, start);
        var due = start.AddHours(-10);
        Assert.Equal([due], await JobsAsync(c, id));

        await RunReminderAsync(c, id, due);
        Assert.Empty(await OutboundAsync(c));
        var eightAm = new DateTime(2030, 12, 10, 13, 0, 0, DateTimeKind.Utc); // 08:00 EST
        Assert.Equal([eightAm], await JobsAsync(c, id));
        Assert.Null((await AppointmentAsync(c, id)).ReminderSentAt);

        await RunReminderAsync(c, id, eightAm);
        var message = Assert.Single(await OutboundAsync(c));
        Assert.Equal((c.Phone, "Reminder: your appointment at " + c.RooftopName + " is Tue, Dec 10 at 9:00 AM."), (message.ToAddress, message.Body));
    }

    /// <summary>Ruling 6: the configured template is used; a missing or deleted one falls back to the built-in text.</summary>
    [Fact]
    public async Task Reminder_template_and_missing_template_fallback()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        Guid template;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var t = new MessageTemplate
            {
                TenantId = c.TenantId, Name = "Reminder", Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}}, see you {{appointment.start}}!",
            };
            db.Add(t);
            await db.SaveChangesAsync();
            template = t.Id;
        }

        c.Settings[AppointmentReminderJobHandler.TemplateSettingKey] = template.ToString();
        var (first, _) = await CreateOkAsync(c, Start);
        await RunReminderAsync(c, first, Start.AddHours(-24));
        Assert.Equal("Hi Pat, see you Tue, Dec 10 at 2:30 PM!", Assert.Single(await OutboundAsync(c)).Body);

        // Deleted template: built-in text.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<MessageTemplate>().Where(t => t.Id == template).ExecuteUpdateAsync(u => u.SetProperty(t => t.IsDeleted, true));
        var (second, _) = await CreateOkAsync(c, Start.AddDays(1));
        await RunReminderAsync(c, second, Start.AddDays(1).AddHours(-24));
        Assert.Equal(BuiltIn(c, "Wed, Dec 11 at 2:30 PM"), (await OutboundAsync(c))[1].Body);

        // Missing template: built-in text.
        c.Settings[AppointmentReminderJobHandler.TemplateSettingKey] = Guid.NewGuid().ToString();
        var (third, _) = await CreateOkAsync(c, Start.AddDays(2));
        await RunReminderAsync(c, third, Start.AddDays(2).AddHours(-24));
        Assert.Equal(BuiltIn(c, "Thu, Dec 12 at 2:30 PM"), (await OutboundAsync(c))[2].Body);
    }

    // ---------------------------------------------------------------- fix round 1

    /// <summary>I1: a sent reminder is not the lead's first response: FirstResponseAt stays null and the SLA job stays.</summary>
    [Fact]
    public async Task Reminder_does_not_count_as_first_response()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        var leadId = await LeadAsync(c);
        var (id, _) = await CreateOkAsync(c, Start, type: "Service");
        await RunReminderAsync(c, id, Start.AddHours(-24));
        var message = Assert.Single(await OutboundAsync(c));
        Assert.False(message.CountsAsResponse);

        // Send it as the crm-messages consumer would.
        var time = new FixedTime(Start.AddHours(-24));
        var settings = new FakeSettings(c.Settings);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail());
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Equal(SendOutcome.Sent, await messages.SendQueuedAsync(db, message.Id, Ct));
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(DeliveryStatus.Sent, (await OutboundAsync(c))[0].DeliveryStatus);
        Assert.Null(await ReadAsync(c.TenantId, db => db.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.FirstResponseAt).SingleAsync()));
        Assert.Single(await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT 1 FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", c.TenantId), ("@k", CrmEvents.FirstResponseDueJob), ("@r", leadId)));
    }

    /// <summary>I2: the status endpoint needs a current If-Match.</summary>
    [Fact]
    public async Task Status_requires_if_match()
    {
        var c = await SetupAsync();
        var (id, etag) = await CreateOkAsync(c, Start);
        await ProblemAsync(await StatusAsync(c, id, "Confirmed", sendETag: false), HttpStatusCode.PreconditionRequired, ErrorBase + "precondition-required");
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, id, "Confirmed", etag: etag)).StatusCode);
        // The ETag from before the change is stale now.
        await ProblemAsync(await StatusAsync(c, id, "Cancelled", etag: etag), HttpStatusCode.PreconditionFailed, ErrorBase + "precondition-failed");
        Assert.Equal(AppointmentStatus.Confirmed, (await AppointmentAsync(c, id)).Status);
        var showed = await StatusAsync(c, id, "Showed");
        Assert.Equal(HttpStatusCode.NoContent, showed.StatusCode);
        Assert.Equal(await ETagAsync(c, id), showed.Headers.ETag!.Tag);
    }

    /// <summary>M1: Showed with no open opportunity creates none.</summary>
    [Fact]
    public async Task Showed_without_open_opportunity_creates_none()
    {
        var c = await SetupAsync();
        var lost = await OpportunityAsync(c, OpportunityStage.New);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Opportunity>().Where(o => o.Id == lost).ExecuteUpdateAsync(u => u.SetProperty(o => o.Stage, OpportunityStage.Lost)
                .SetProperty(o => o.LostReason, "gone").SetProperty(o => o.ClosedAt, DateTime.UtcNow));
        var (id, _) = await CreateOkAsync(c, Start, type: "Service");
        Assert.Equal(HttpStatusCode.NoContent, (await StatusAsync(c, id, "Showed")).StatusCode);
        Assert.Equal(AppointmentStatus.Showed, (await AppointmentAsync(c, id)).Status);
        Assert.Equal(1, await ReadAsync(c.TenantId, db => db.Set<Opportunity>().CountAsync()));
        Assert.Equal(OpportunityStage.Lost, await StageAsync(c, lost));
        Assert.Empty(await OutboxAsync(c.TenantId, CrmEvents.OpportunityStatusChanged));
    }

    /// <summary>M2: rooftop isolation, a deleted appointment's job, and overlap across rooftops.</summary>
    [Fact]
    public async Task Rooftop_isolation_deleted_appointment_and_cross_rooftop_overlap()
    {
        var c = await SetupAsync();
        await SmsOptInAsync(c);
        // A user scheduling at B only books an appointment there; the caller (A only) cannot see or change it.
        var atB = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, atB.UserId, Scheduler, c.B);
        var created = await CreateAsync(c, Start, rooftopId: c.B, as_: atB);
        var hidden = (await JsonAsync(created, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var hiddenTag = created.Headers.ETag!.Tag;
        var (visible, _) = await CreateOkAsync(c, Start.AddDays(1));

        await ProblemAsync(await c.User.Client.GetAsync($"/api/appointments/{hidden}"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await PatchAsync(c, hidden, new { notes = "x" }, hiddenTag), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await StatusAsync(c, hidden, "Cancelled", etag: hiddenTag), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(AppointmentStatus.Scheduled, (await AppointmentAsync(c, hidden)).Status);
        var list = await JsonAsync(await c.User.Client.GetAsync("/api/appointments"), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(visible, list.GetProperty("items")[0].GetProperty("id").GetGuid());

        // Overlap is per user, whatever the rooftop: a rep at both rooftops is busy at A while booked at B.
        var rep = await UserAsync(c.TenantId, ["appointment.write"], c.A, c.B);
        await JsonAsync(await CreateAsync(c, Start.AddDays(2), userId: rep, rooftopId: c.B, as_: atB), HttpStatusCode.Created);
        await ProblemAsync(await CreateAsync(c, Start.AddDays(2).AddMinutes(30), userId: rep), HttpStatusCode.Conflict, Overlap);

        // A deleted appointment's reminder job does nothing.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<Appointment>().Where(a => a.Id == visible).ExecuteUpdateAsync(u => u.SetProperty(a => a.IsDeleted, true));
        await RunReminderAsync(c, visible, Start.AddDays(1).AddHours(-24));
        Assert.Empty(await OutboundAsync(c));
    }

    /// <summary>M5: a reschedule re-checks the current assignee even when it is not being changed.</summary>
    [Fact]
    public async Task Reschedule_revalidates_current_assignee()
    {
        var c = await SetupAsync();
        var disabled = await UserAsync(c.TenantId, ["appointment.write"], c.A);
        var (first, firstTag) = await CreateOkAsync(c, Start, userId: disabled);
        var (second, secondTag) = await CreateOkAsync(c, Start, userId: c.Rep);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await db.Set<User>().Where(u => u.Id == disabled).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, UserStatus.Disabled));
            // The rep loses appointment.write at A (their role there is removed).
            await db.Set<UserRooftopRole>().Where(r => r.UserId == c.Rep).ExecuteDeleteAsync();
        }

        var later = Start.AddDays(1);
        foreach (var (id, tag) in new[] { (first, firstTag), (second, secondTag) })
        {
            var problem = await ProblemAsync(await PatchAsync(c, id, new { scheduledStart = later, scheduledEnd = later.AddHours(1) }, tag),
                HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("userId", out _));
            Assert.Equal(Start, (await AppointmentAsync(c, id)).ScheduledStart);
        }

        // Reassigning to an eligible user lets the reschedule through.
        var other = await UserAsync(c.TenantId, ["appointment.write"], c.A);
        Assert.Equal(HttpStatusCode.NoContent,
            (await PatchAsync(c, first, new { userId = other, scheduledStart = later, scheduledEnd = later.AddHours(1) }, firstTag)).StatusCode);
    }
}
