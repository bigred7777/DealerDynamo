using System.Globalization;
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
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 13: sales processes (cadences), enrollment, process tasks, automated steps and the stop rules.</summary>
[Collection("platform")]
public sealed class ProcessTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string Eastern = "Eastern Standard Time";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] LeadWrite = ["customer.read", "lead.read", "lead.write"];
    private static readonly string[] Configure = ["crm.configure"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles

    private const string PostalAddress = "1 Main St, Springfield, IL 62701";

    /// <summary>Tenant settings: the zone and, unless <paramref name="postalAddress"/> is false, the postal address of email footers (I3).</summary>
    private sealed class FakeSettings(string zoneId, bool postalAddress = true) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active,
                postalAddress
                    ? new Dictionary<string, string> { ["TimeZone"] = zoneId, [EmailFooter.PostalAddressKey] = PostalAddress }
                    : new Dictionary<string, string> { ["TimeZone"] = zoneId }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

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

    /// <summary>
    /// The services of one test, built by hand around a settable clock. <see cref="Start"/> is a whole hour 30 days ahead at 14:00Z
    /// (09:00 or 10:00 in New York), so the jobs these tests schedule are never due on the real clock (no other host claims them).
    /// </summary>
    private sealed record Ctx(
        Guid TenantId, Guid A, Guid B, Guid Rep, Guid Bdc, string OurNumber, DateTime Start, FixedTime Time, EnrollmentService Enrollments,
        LeadProcessor Processor, MessageService Messages, ProcessStepJobHandler Handler, InboundMessageService Inbound, CustomerService Customers);

    private static DateTime FutureStart() => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(30).AddHours(14), DateTimeKind.Utc);

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private static UnsubscribeTokens Tokens(bool key = true) =>
        new(new UnsubscribeOptions { SigningKey = key ? ApiFactory.UnsubscribeSigningKey : null, PublicBaseUrl = ApiFactory.UnsubscribePublicBaseUrl });

    private async Task<Ctx> SetupAsync(
        string zoneId = Eastern, LeadSourceCategory? ruleCategory = null, DateTime? start = null, bool postalAddress = true, bool unsubscribeKey = true)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Proc");
        // Plan 4 Task 6: the sending gate is open (both channels entitled and live).
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a, b]);
        var ours = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", ours, "crm");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        var rep = await UserAsync(tenantId, a, "Rep");
        var bdc = await UserAsync(tenantId, a, "Bdc");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var team = new Team { TenantId = tenantId, Name = "Sales " + Guid.NewGuid().ToString("N")[..8], RooftopId = a };
            var bdcTeam = new Team { TenantId = tenantId, Name = "BDC " + Guid.NewGuid().ToString("N")[..8], RooftopId = a };
            db.AddRange(team, bdcTeam);
            db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = rep });
            db.Add(new TeamMember { TenantId = tenantId, TeamId = bdcTeam.Id, UserId = bdc });
            db.Add(new LeadRoutingRule
            {
                TenantId = tenantId, RooftopId = a, Priority = 1, TeamId = team.Id, IsActive = true, AlsoAssignBdc = true, BdcTeamId = bdcTeam.Id,
                MatchCategory = ruleCategory,
            });
            await db.SaveChangesAsync();
        }

        var startAt = start ?? FutureStart();
        var time = new FixedTime(startAt);
        var settings = new FakeSettings(zoneId, postalAddress);
        var customers = new CustomerService(time);
        var enrollments = new EnrollmentService(time, NullLogger<EnrollmentService>.Instance);
        var processor = new LeadProcessor(customers, new LeadRouter(), enrollments, settings, time, NullLogger<LeadProcessor>.Instance);
        var messages = CrmTestData.Messages(settings, time, new NullSms(), new NullEmail(), Tokens(unsubscribeKey));
        var handler = new ProcessStepJobHandler(messages, enrollments, time, NullLogger<ProcessStepJobHandler>.Instance);
        var stopper = new ProcessEnrollmentStopper(enrollments);
        var revocations = new RevocationService(customers, settings, stopper, time, NullLogger<RevocationService>.Instance);
        var inbound = new InboundMessageService(customers, new LeadIntake(time), processor, revocations, stopper, time, NullLogger<InboundMessageService>.Instance);
        return new Ctx(tenantId, a, b, rep, bdc, ours, startAt, time, enrollments, processor, messages, handler, inbound, customers);
    }

    private async Task<Guid> UserAsync(Guid tenantId, Guid rooftopId, string name)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new User { Id = id, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = name, Status = UserStatus.Active });
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, tenantId, id, ["lead.write"], rooftopId);
        return id;
    }

    private async Task<Guid> TemplateAsync(Ctx c, ContactChannel channel, string body = "Hi {{customer.firstName}}, checking in.")
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var t = new MessageTemplate
        {
            TenantId = c.TenantId, Name = channel + " " + Guid.NewGuid().ToString("N")[..6], Channel = channel, Body = body,
            Subject = channel == ContactChannel.Email ? "Your visit" : null,
        };
        db.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private sealed record StepSpec(TaskType Type, int Offset, bool Auto = false, Guid? TemplateId = null, string? Title = null);

    /// <summary>A process with steps (sequence 1, 2, …), inserted directly (configuration validation has its own test).</summary>
    private async Task<(Guid ProcessId, List<Guid> StepIds)> ProcessAsync(Ctx c, LeadSourceCategory? category, params StepSpec[] steps)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var process = new SalesProcess { TenantId = c.TenantId, Name = "P " + Guid.NewGuid().ToString("N")[..6], AppliesToSourceCategory = category };
        db.Add(process);
        var ids = new List<Guid>();
        foreach (var (s, i) in steps.Select((s, i) => (s, i)))
        {
            var step = new SalesProcessStep
            {
                TenantId = c.TenantId, SalesProcessId = process.Id, Sequence = i + 1, StepType = s.Type, OffsetMinutes = s.Offset, Title = s.Title,
                MessageTemplateId = s.TemplateId, AutoSend = s.Auto,
            };
            db.Add(step);
            ids.Add(step.Id);
        }

        await db.SaveChangesAsync();
        return (process.Id, ids);
    }

    private sealed record NewLead(Guid LeadId, Guid CustomerId, string Phone, string Email, LeadProcessingOutcome Outcome);

    private async Task<NewLead> LeadAsync(Ctx c, LeadSourceCategory category = LeadSourceCategory.Internet, string? phone = null, string? email = null,
        Guid? rooftopId = null)
    {
        phone ??= FictionalPhone();
        email ??= $"pat{Guid.NewGuid():N}@customer.example";
        var lead = new LeadReceived(LeadReceived.CurrentVersion, Guid.Empty, rooftopId ?? c.A, category + " source", category, LeadType.Sales, null,
            new LeadPerson("Pat", "Zebulon", email, phone, null), new DesiredVehicle(2026, "Hondo", "Civix", null, null, null, true),
            null, null, null, null, null);
        IntakeResult accepted;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            accepted = await new LeadIntake(c.Time).AcceptAsync(db, new IntakeInput(lead.RooftopId, "adf", "adf-http",
                Encoding.UTF8.GetBytes($"<adf>{Guid.NewGuid()}</adf>"), lead, null, null), Ct);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var result = await c.Processor.ProcessAsync(db, accepted.Lead!, Ct);
            var customerId = await db.Set<Lead>().Where(l => l.Id == result.LeadId).Select(l => l.CustomerId).SingleAsync();
            return new NewLead(result.LeadId, customerId, phone, email, result.Outcome);
        }
    }

    private async Task ConsentAsync(Ctx c, Guid customerId, string phone, ConsentBasis basis, string? evidence)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        db.Add(new ContactConsent
        {
            TenantId = c.TenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = c.Start.AddDays(-1), Basis = basis, EvidenceRef = evidence,
        });
        await db.SaveChangesAsync();
    }

    private Task WrittenSmsConsentAsync(Ctx c, NewLead lead) => ConsentAsync(c, lead.CustomerId, lead.Phone, ConsentBasis.Written, "form:" + Guid.NewGuid());

    /// <summary>Runs the step job as SchedulerHost does: one transaction, handler, save, commit.</summary>
    private async Task RunJobAsync(Ctx c, Guid enrollmentId)
    {
        await using var db = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await c.Handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, CrmEvents.ProcessStepJob, enrollmentId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        await tx.CommitAsync(Ct);
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    private Task<List<ProcessEnrollment>> EnrollmentsAsync(Ctx c, Guid leadId) =>
        ReadAsync(c.TenantId, db => db.Set<ProcessEnrollment>().AsNoTracking().Where(e => e.LeadId == leadId).OrderBy(e => e.CreatedAt).ToListAsync());

    private async Task<ProcessEnrollment> EnrollmentAsync(Ctx c, Guid leadId) => Assert.Single(await EnrollmentsAsync(c, leadId));

    private Task<List<CrmTask>> TasksAsync(Ctx c, Guid leadId) =>
        ReadAsync(c.TenantId, db => db.Set<CrmTask>().AsNoTracking().Where(t => t.LeadId == leadId).OrderBy(t => t.DueAt).ToListAsync());

    private Task<List<Message>> OutboundAsync(Ctx c, Guid leadId) =>
        ReadAsync(c.TenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.LeadId == leadId && m.Direction == Direction.Outbound).ToListAsync());

    private Task<List<Activity>> SkipNotesAsync(Ctx c, Guid leadId) =>
        ReadAsync(c.TenantId, db => db.Set<Activity>().AsNoTracking()
            .Where(a => a.LeadId == leadId && a.Outcome == ProcessStepJobHandler.SkippedOutcome).ToListAsync());

    private async Task<List<DateTime>> JobsAsync(Ctx c, Guid refId) =>
        (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
            ("@t", c.TenantId), ("@k", CrmEvents.ProcessStepJob), ("@r", refId)))
        .Select(r => (DateTime)r[0]!).ToList();

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    // ---------------------------------------------------------------- brief tests

    [Fact]
    public async Task New_internet_lead_enrolls_and_gets_tasks()
    {
        var c = await SetupAsync(ruleCategory: LeadSourceCategory.Internet);
        var emailTemplate = await TemplateAsync(c, ContactChannel.Email);
        var smsTemplate = await TemplateAsync(c, ContactChannel.Sms);
        // The null-category process is the fallback; created first, so "oldest wins" would pick it if category matching were ignored.
        var (fallback, fallbackSteps) = await ProcessAsync(c, null, new StepSpec(TaskType.Call, 30, Title: "Fallback call"));
        var (internet, steps) = await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 5, Title: "Call within 5 minutes"),
            new StepSpec(TaskType.Email, 1440, TemplateId: emailTemplate),
            new StepSpec(TaskType.Sms, 2880, Auto: true, TemplateId: smsTemplate));

        var lead = await LeadAsync(c);
        Assert.Equal(LeadProcessingOutcome.Created, lead.Outcome);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((internet, EnrollmentStatus.Active, c.Start, steps[2]), (enrollment.SalesProcessId, enrollment.Status, enrollment.EnrolledAt, enrollment.CurrentStepId));

        // Manual steps become tasks for the routed salesperson; the auto step does not.
        var tasks = await TasksAsync(c, lead.LeadId);
        Assert.Equal(2, tasks.Count);
        Assert.Equal((steps[0], TaskType.Call, c.Start.AddMinutes(5), "Call within 5 minutes"), (tasks[0].ProcessStepId, tasks[0].Type, tasks[0].DueAt, tasks[0].Title));
        Assert.Equal((steps[1], TaskType.Email, c.Start.AddMinutes(1440)), (tasks[1].ProcessStepId, tasks[1].Type, tasks[1].DueAt));
        Assert.All(tasks, t => Assert.Equal((c.Rep, TaskStatus.Open, lead.CustomerId), (t.AssignedUserId, t.Status, t.CustomerId)));
        Assert.False(string.IsNullOrWhiteSpace(tasks[1].Title));
        // The first auto step's job, at EnrolledAt + its offset.
        Assert.Equal([c.Start.AddMinutes(2880)], await JobsAsync(c, enrollment.Id));

        // A phone lead has no matching process and falls back to the null-category one; no rule matches Phone, so nobody is assigned
        // and the task stays unassigned.
        var phoneLead = await LeadAsync(c, LeadSourceCategory.Phone);
        var phoneEnrollment = await EnrollmentAsync(c, phoneLead.LeadId);
        Assert.Equal((fallback, (Guid?)null), (phoneEnrollment.SalesProcessId, phoneEnrollment.CurrentStepId));
        var phoneTask = Assert.Single(await TasksAsync(c, phoneLead.LeadId));
        Assert.Equal((fallbackSteps[0], (Guid?)null), (phoneTask.ProcessStepId, phoneTask.AssignedUserId));
        Assert.Empty(await JobsAsync(c, phoneEnrollment.Id));

        // No salesperson but a BDC user: tasks go to the BDC user.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await db.Set<Lead>().Where(l => l.Id == lead.LeadId).ExecuteUpdateAsync(u => u.SetProperty(l => l.AssignedUserId, (Guid?)null));
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Equal(1, await c.Enrollments.StopAsync(db, lead.LeadId, "test", autoOnly: false, Ct));
            await db.SaveChangesAsync(Ct);
            var again = await c.Enrollments.EnrollAsync(db, lead.LeadId, internet, Ct);
            Assert.Equal(EnrollOutcome.Enrolled, again.Outcome);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        var bdcTasks = (await TasksAsync(c, lead.LeadId)).Where(t => t.Status == TaskStatus.Open).ToList();
        Assert.Equal(2, bdcTasks.Count);
        Assert.All(bdcTasks, t => Assert.Equal(c.Bdc, t.AssignedUserId));
    }

    [Fact]
    public async Task Auto_sms_step_sends_at_offset()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms, "Hi {{customer.firstName}}, still interested in the {{vehicle.model}}?");
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal([c.Start.AddMinutes(1440)], await JobsAsync(c, enrollment.Id));

        // A minute early (a stale run): nothing happens.
        c.Time.Now = c.Start.AddMinutes(1439);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        Assert.Equal(steps[0], (await EnrollmentAsync(c, lead.LeadId)).CurrentStepId);

        // At the offset: one Automated SMS to the customer's primary number, linked to the lead; the enrollment completes.
        c.Time.Now = c.Start.AddMinutes(1440);
        await RunJobAsync(c, enrollment.Id);
        var message = Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal((MessagePurpose.Automated, DeliveryStatus.Queued, lead.Phone), (message.Purpose, message.DeliveryStatus, message.ToAddress));
        Assert.Equal("Hi Pat, still interested in the Civix?" + MessageService.SmsStopFooter, message.Body);
        var done = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Completed, (Guid?)null), (done.Status, done.CurrentStepId));
        Assert.True(await ReadAsync(c.TenantId, db => db.Set<OutboxMessage>().AnyAsync(m => m.RoutingKey == CrmEvents.MessageQueued)));

        // Running again sends nothing more.
        await RunJobAsync(c, enrollment.Id);
        Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Empty(await SkipNotesAsync(c, lead.LeadId));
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
    public async Task Auto_step_due_while_suspended_fails_and_the_enrollment_completes()
    {
        // Final review C1: a cadence step due while the dealer is Suspended. Its text is failed by the sending gate (tenant-inactive) without a
        // provider call, the enrollment moves on and completes, nothing goes out after reactivation, and nothing logs at Error or above.
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms, "Hi {{customer.firstName}}, still interested?");
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 60, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Suspended);

        var capture = new CapturingLoggerProvider();
        using var logs = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var sms = new CountingSms();
        var messages = CrmTestData.Messages(new FakeSettings(Eastern), c.Time, sms, new NullEmail(), Tokens(), logs);
        var handler = new ProcessStepJobHandler(messages, c.Enrollments, c.Time, logs.CreateLogger<ProcessStepJobHandler>());
        async Task RunAsync()
        {
            await using var db = TenantScope.Create(Sql, c.TenantId);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), c.TenantId, CrmEvents.ProcessStepJob, enrollment.Id, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        c.Time.Now = c.Start.AddMinutes(60);
        await RunAsync();
        var message = Assert.Single(await OutboundAsync(c, lead.LeadId));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(SendOutcome.Failed, await messages.SendQueuedAsync(db, message.Id, Ct));
        Assert.Equal(DeliveryStatus.Failed, Assert.Single(await OutboundAsync(c, lead.LeadId)).DeliveryStatus);
        Assert.True(await ReadAsync(c.TenantId, db => db.Set<Activity>().AnyAsync(a => a.LeadId == lead.LeadId && a.Outcome == MessageService.FailedOutcome
            && a.Body!.Contains(SendGateReasons.TenantInactive))));
        Assert.Equal(0, sms.Calls);
        var done = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Completed, (Guid?)null), (done.Status, done.CurrentStepId));

        // Reactivated: the failed text stays failed and the completed enrollment sends nothing more.
        await CrmTestData.SetTenantStatusAsync(Sql, c.TenantId, TenantStatus.Active);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await messages.SendQueuedAsync(db, message.Id, Ct);
        await RunAsync();
        Assert.Equal(DeliveryStatus.Failed, Assert.Single(await OutboundAsync(c, lead.LeadId)).DeliveryStatus);
        Assert.Equal(0, sms.Calls);
        Assert.DoesNotContain(capture.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Auto_step_without_optin_is_skipped_with_note()
    {
        var c = await SetupAsync();
        var sms = await TemplateAsync(c, ContactChannel.Sms);
        var email = await TemplateAsync(c, ContactChannel.Email);
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Sms, 60, Auto: true, TemplateId: sms),
            new StepSpec(TaskType.Email, 120, Auto: true, TemplateId: email));
        var lead = await LeadAsync(c); // no SMS consent at all
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        c.Time.Now = c.Start.AddMinutes(60);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        var note = Assert.Single(await SkipNotesAsync(c, lead.LeadId));
        Assert.Equal((ActivityKind.Note, (Direction?)null, lead.CustomerId), (note.Kind, note.Direction, note.CustomerId));
        Assert.Contains(ConsentPolicy.SmsNoOptIn, note.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(lead.Phone, note.Body, StringComparison.Ordinal);
        // Skipped: on to the email step, scheduled at its own offset from enrollment.
        Assert.Equal(steps[1], (await EnrollmentAsync(c, lead.LeadId)).CurrentStepId);
        Assert.Equal([c.Start.AddMinutes(120)], await JobsAsync(c, enrollment.Id));

        c.Time.Now = c.Start.AddMinutes(120);
        await RunJobAsync(c, enrollment.Id);
        var sent = Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal((lead.Email, MessagePurpose.Automated), (sent.ToAddress, sent.Purpose));
        Assert.Equal(EnrollmentStatus.Completed, (await EnrollmentAsync(c, lead.LeadId)).Status);
    }

    [Fact]
    public async Task Quiet_hours_defer_auto_step()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        // 14:00Z + 12 h = 02:00Z: 21:00 or 22:00 in New York, outside 08:00-21:00.
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 720, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        var due = c.Start.AddMinutes(720);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var local = TimeZoneInfo.ConvertTimeFromUtc(due, zone);
        Assert.True(local.Hour >= 21);
        var expected = TimeZoneInfo.ConvertTimeToUtc(local.Date.AddDays(1).AddHours(8), zone);

        c.Time.Now = due;
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        Assert.Empty(await SkipNotesAsync(c, lead.LeadId));
        Assert.Equal(steps[0], (await EnrollmentAsync(c, lead.LeadId)).CurrentStepId);
        Assert.Equal([expected], await JobsAsync(c, enrollment.Id));

        c.Time.Now = expected;
        await RunJobAsync(c, enrollment.Id);
        Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal(EnrollmentStatus.Completed, (await EnrollmentAsync(c, lead.LeadId)).Status);
    }

    [Fact]
    public async Task Reply_stops_auto_steps_keeps_tasks()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 0, Title: "Call"),
            new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        Assert.Single(await JobsAsync(c, enrollment.Id));

        c.Time.Now = c.Start.AddMinutes(10);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var result = await c.Inbound.HandleSmsAsync(db, c.A, new InboundSms(lead.Phone, c.OurNumber, "Sounds good, what time works?", "SM" + Guid.NewGuid().ToString("N")), Ct);
            Assert.Equal(InboundOutcome.Appended, result.Outcome);
        }

        Assert.Empty(await JobsAsync(c, enrollment.Id));
        var after = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Paused, (Guid?)null, EnrollmentStopReasons.CustomerReplied), (after.Status, after.CurrentStepId, after.StopReason));
        var task = Assert.Single(await TasksAsync(c, lead.LeadId));
        Assert.Equal(TaskStatus.Open, task.Status);

        // A stray run of the old job sends nothing.
        c.Time.Now = c.Start.AddMinutes(1440);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
    }

    [Fact]
    public async Task Lost_lead_stops_everything()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 0, Title: "Call"),
            new StepSpec(TaskType.Email, 60, Title: "Email"),
            new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        var done = (await TasksAsync(c, lead.LeadId))[0];
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<CrmTask>().Where(t => t.Id == done.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, TaskStatus.Completed));

        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var row = await db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == lead.LeadId);
            var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(c.Time), c.Processor, c.Enrollments, c.Time);
            var result = await service.ChangeStatusAsync(lead.LeadId, row.RowVersion, LeadStatus.Lost, "Bought elsewhere", new HashSet<Guid> { c.A }, Ct);
            Assert.Equal(PipelineOutcome.Ok, result.Outcome);
        }

        var stopped = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Stopped, "lead-lost", (Guid?)null), (stopped.Status, stopped.StopReason, stopped.CurrentStepId));
        var tasks = await TasksAsync(c, lead.LeadId);
        Assert.Equal([TaskStatus.Completed, TaskStatus.Cancelled], tasks.Select(t => t.Status));
        Assert.Empty(await JobsAsync(c, enrollment.Id));

        // A Lost opportunity stops its lead's process the same way.
        var second = await LeadAsync(c);
        var secondEnrollment = await EnrollmentAsync(c, second.LeadId);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var opp = await db.Set<Opportunity>().AsNoTracking().SingleAsync(o => o.LeadId == second.LeadId);
            var service = new OpportunityService(db, c.Enrollments, c.Time);
            var result = await service.ChangeStageAsync(opp.Id, opp.RowVersion, OpportunityStage.Lost, "Price", null, new HashSet<Guid> { c.A }, new HashSet<Guid>(), Ct);
            Assert.Equal(PipelineOutcome.Ok, result.Outcome);
        }

        var oppStopped = await EnrollmentAsync(c, second.LeadId);
        Assert.Equal((EnrollmentStatus.Stopped, EnrollmentService.OpportunityLostReason), (oppStopped.Status, oppStopped.StopReason));
        Assert.All(await TasksAsync(c, second.LeadId), t => Assert.Equal(TaskStatus.Cancelled, t.Status));
        Assert.Empty(await JobsAsync(c, secondEnrollment.Id));
    }

    [Fact]
    public async Task Only_one_active_enrollment_per_lead()
    {
        var c = await SetupAsync();
        var (processId, _) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Call, 0, Title: "Call"));
        var lead = await LeadAsync(c);
        var first = await EnrollmentAsync(c, lead.LeadId);

        // Enrolling again is a no-op that names the active enrollment.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var again = await c.Enrollments.EnrollAsync(db, lead.LeadId, processId, Ct);
            Assert.Equal((EnrollOutcome.AlreadyEnrolled, (Guid?)first.Id), (again.Outcome, again.EnrollmentId));
            await db.SaveChangesAsync(Ct);
        }

        Assert.Single(await TasksAsync(c, lead.LeadId));

        // The database refuses a second Active row.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            db.Add(new ProcessEnrollment { TenantId = c.TenantId, SalesProcessId = processId, LeadId = lead.LeadId, Status = EnrollmentStatus.Active, EnrolledAt = c.Start });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
            Assert.True(CustomerService.IsUniqueViolation(e));
        }

        // Once stopped, two concurrent enrollments make exactly one.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await c.Enrollments.StopAsync(db, lead.LeadId, "test", autoOnly: false, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        async Task<EnrollOutcome> EnrollOnce()
        {
            await using var db = TenantScope.Create(Sql, c.TenantId);
            return (await LeadTransaction.RunAsync(db, token => c.Enrollments.EnrollAsync(db, lead.LeadId, processId, token), Ct)).Outcome;
        }

        var outcomes = await Task.WhenAll(EnrollOnce(), EnrollOnce());
        Assert.Equal([EnrollOutcome.Enrolled, EnrollOutcome.AlreadyEnrolled], outcomes.Order());
        var all = await EnrollmentsAsync(c, lead.LeadId);
        Assert.Equal(2, all.Count);
        Assert.Single(all, e => e.Status == EnrollmentStatus.Active);
    }

    [Fact]
    public async Task Auto_send_requires_matching_template()
    {
        var c = await SetupAsync();
        var sms = await TemplateAsync(c, ContactChannel.Sms);
        var email = await TemplateAsync(c, ContactChannel.Email);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, user.UserId, Configure, c.A, c.B);
        var client = user.Client;

        async Task<JsonElement> Invalid(object step)
        {
            var root = await JsonAsync(await client.PostAsJsonAsync("/api/crm/sales-processes", new { name = "Bad", steps = new[] { step } }), HttpStatusCode.BadRequest);
            Assert.Equal(ErrorBase + "validation-failed", root.GetProperty("type").GetString());
            return root.GetProperty("errors");
        }

        Assert.True((await Invalid(new { sequence = 1, stepType = "Sms", offsetMinutes = 0, autoSend = true })).TryGetProperty("steps[0].messageTemplateId", out _));
        Assert.True((await Invalid(new { sequence = 1, stepType = "Sms", offsetMinutes = 0, autoSend = true, messageTemplateId = email }))
            .TryGetProperty("steps[0].messageTemplateId", out _));
        Assert.True((await Invalid(new { sequence = 1, stepType = "Email", offsetMinutes = 0, autoSend = true, messageTemplateId = sms }))
            .TryGetProperty("steps[0].messageTemplateId", out _));
        Assert.True((await Invalid(new { sequence = 1, stepType = "Call", offsetMinutes = 0, autoSend = true, messageTemplateId = sms }))
            .TryGetProperty("steps[0].autoSend", out _));
        Assert.True((await Invalid(new { sequence = 1, stepType = "Sms", offsetMinutes = 0, autoSend = true, messageTemplateId = Guid.NewGuid() }))
            .TryGetProperty("steps[0].messageTemplateId", out _));
        Assert.True((await Invalid(new { sequence = 1, stepType = "Call", offsetMinutes = -1 })).TryGetProperty("steps[0].offsetMinutes", out _));

        var created = await JsonAsync(await client.PostAsJsonAsync("/api/crm/sales-processes", new
        {
            name = "Internet cadence", appliesToSourceCategory = "Internet",
            steps = new object[]
            {
                new { sequence = 1, stepType = "Call", offsetMinutes = 5, title = "Call" },
                new { sequence = 2, stepType = "Sms", offsetMinutes = 1440, title = "Text", messageTemplateId = sms, autoSend = true },
            },
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var get = await client.GetAsync($"/api/crm/sales-processes/{id}");
        var view = await JsonAsync(get, HttpStatusCode.OK);
        Assert.Equal("Internet", view.GetProperty("appliesToSourceCategory").GetString());
        var viewSteps = view.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal([false, true], viewSteps.Select(s => s.GetProperty("autoSend").GetBoolean()));
        var smsStepId = viewSteps[1].GetProperty("id").GetGuid();

        // PUT replaces the steps (same sequence keeps its id), needs If-Match, and applies the same rules.
        var noMatch = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/sales-processes/{id}") { Content = JsonContent.Create(new { name = "x", steps = Array.Empty<object>() }) };
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(noMatch)).StatusCode);
        var badPut = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/sales-processes/{id}")
        {
            Content = JsonContent.Create(new { name = "x", steps = new[] { new { sequence = 2, stepType = "Sms", offsetMinutes = 10, autoSend = true, messageTemplateId = email } } }),
        };
        badPut.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.Tag);
        await JsonAsync(await client.SendAsync(badPut), HttpStatusCode.BadRequest);
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/sales-processes/{id}")
        {
            Content = JsonContent.Create(new { name = "Internet v2", appliesToSourceCategory = "Internet", isActive = true,
                steps = new[] { new { sequence = 2, stepType = "Sms", offsetMinutes = 60, autoSend = true, messageTemplateId = sms } } }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.Tag);
        await JsonAsync(await client.SendAsync(put), HttpStatusCode.NoContent);
        var after = await JsonAsync(await client.GetAsync($"/api/crm/sales-processes/{id}"), HttpStatusCode.OK);
        var only = Assert.Single(after.GetProperty("steps").EnumerateArray());
        Assert.Equal((smsStepId, 60), (only.GetProperty("id").GetGuid(), only.GetProperty("offsetMinutes").GetInt32()));
        var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/sales-processes/{id}") { Content = JsonContent.Create(new { name = "x", steps = Array.Empty<object>() }) };
        stale.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(stale)).StatusCode);

        var list = await JsonAsync(await client.GetAsync("/api/crm/sales-processes?page=1&pageSize=10"), HttpStatusCode.OK);
        Assert.Equal(1, list.GetProperty("total").GetInt32());

        // Tenant-wide configuration: crm.configure at only one rooftop may read but not write; lead.write alone may not even read.
        var partial = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, partial.UserId, Configure, c.A);
        await JsonAsync(await partial.Client.GetAsync($"/api/crm/sales-processes/{id}"), HttpStatusCode.OK);
        await JsonAsync(await partial.Client.PostAsJsonAsync("/api/crm/sales-processes", new { name = "Mine", steps = Array.Empty<object>() }), HttpStatusCode.Forbidden);
        var staff = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, staff.UserId, LeadWrite, c.A);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.Client.GetAsync("/api/crm/sales-processes")).StatusCode);

        // DELETE needs If-Match and soft-deletes.
        var current = await client.GetAsync($"/api/crm/sales-processes/{id}");
        var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/crm/sales-processes/{id}");
        delete.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        await JsonAsync(await client.SendAsync(delete), HttpStatusCode.NoContent);
        await JsonAsync(await client.GetAsync($"/api/crm/sales-processes/{id}"), HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- controller rulings

    [Fact]
    public async Task Duplicate_lead_is_not_enrolled()
    {
        var c = await SetupAsync();
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Call, 0, Title: "Call"));
        var first = await LeadAsync(c);
        var duplicate = await LeadAsync(c, phone: first.Phone, email: first.Email);
        Assert.Equal(LeadProcessingOutcome.Duplicate, duplicate.Outcome);

        Assert.Single(await EnrollmentsAsync(c, first.LeadId));
        Assert.Empty(await EnrollmentsAsync(c, duplicate.LeadId));
        Assert.Empty(await TasksAsync(c, duplicate.LeadId));

        // Asking explicitly does not enroll a duplicate either.
        await using var db = TenantScope.Create(Sql, c.TenantId);
        Assert.Equal(EnrollOutcome.NotEnrollable, (await LeadTransaction.RunAsync(db, t => c.Enrollments.EnrollAsync(db, duplicate.LeadId, null, t), Ct)).Outcome);
    }

    [Fact]
    public async Task Possible_revocation_reschedules_auto_step()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        // An Open possible-revocation flag on the number (raised by an earlier inbound message).
        Guid flagId;
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var conversation = new Conversation { Id = Guid.NewGuid(), TenantId = c.TenantId, CustomerId = lead.CustomerId, Channel = ContactChannel.Sms, RooftopId = c.A };
            var inbound = new Message
            {
                Id = Guid.NewGuid(), TenantId = c.TenantId, ConversationId = conversation.Id, Direction = Direction.Inbound, FromAddress = lead.Phone, Body = "who is this",
                DeliveryStatus = DeliveryStatus.Received, SentAt = c.Start, ProviderMessageId = "SM" + Guid.NewGuid().ToString("N"),
            };
            var flag = new PossibleRevocation
            {
                TenantId = c.TenantId, ContactPoint = lead.Phone, Channel = ContactChannel.Sms, CustomerId = lead.CustomerId, MessageId = inbound.Id,
                DetectedAt = c.Start, Status = PossibleRevocationStatus.Open, Trigger = PossibleRevocationTrigger.WhoIsThis,
            };
            db.AddRange(conversation, inbound, flag);
            await db.SaveChangesAsync();
            flagId = flag.Id;
        }

        var due = c.Start.AddMinutes(1440);
        c.Time.Now = due;
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        Assert.Empty(await SkipNotesAsync(c, lead.LeadId)); // not skipped: staff may dismiss the flag
        Assert.Equal((EnrollmentStatus.Active, (Guid?)steps[0]), ((await EnrollmentAsync(c, lead.LeadId)).Status, (await EnrollmentAsync(c, lead.LeadId)).CurrentStepId));
        Assert.Equal([due.AddHours(24)], await JobsAsync(c, enrollment.Id));

        // Staff dismiss the flag; the retry a day later sends.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await db.Set<PossibleRevocation>().Where(r => r.Id == flagId).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, PossibleRevocationStatus.Dismissed).SetProperty(r => r.DismissReason, "Customer confirmed"));
        c.Time.Now = due.AddHours(24);
        await RunJobAsync(c, enrollment.Id);
        Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal(EnrollmentStatus.Completed, (await EnrollmentAsync(c, lead.LeadId)).Status);
    }

    [Fact]
    public async Task Verbal_consent_skips_automated_step()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 30, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await ConsentAsync(c, lead.CustomerId, lead.Phone, ConsentBasis.Verbal, null);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        c.Time.Now = c.Start.AddMinutes(30);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        var note = Assert.Single(await SkipNotesAsync(c, lead.LeadId));
        Assert.Null(note.Direction);
        Assert.Contains(ConsentPolicy.SmsRequiresWrittenConsent, note.Body, StringComparison.Ordinal);
        var done = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Completed, (Guid?)null), (done.Status, done.CurrentStepId));
    }

    [Fact]
    public async Task Opt_out_reply_stops_auto_steps_via_stopper()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 0, Title: "Call"),
            new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        c.Time.Now = c.Start.AddMinutes(5);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var result = await c.Inbound.HandleSmsAsync(db, c.A, new InboundSms(lead.Phone, c.OurNumber, "STOP", "SM" + Guid.NewGuid().ToString("N")), Ct);
            Assert.Equal(InboundOutcome.OptedOut, result.Outcome);
        }

        Assert.Empty(await JobsAsync(c, enrollment.Id));
        var after = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Paused, (Guid?)null, EnrollmentStopReasons.OptedOut), (after.Status, after.CurrentStepId, after.StopReason));
        Assert.Equal(TaskStatus.Open, Assert.Single(await TasksAsync(c, lead.LeadId)).Status);

        c.Time.Now = c.Start.AddMinutes(1440);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
    }

    [Fact]
    public async Task Concurrent_job_runs_send_step_once()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Sms, 60, Auto: true, TemplateId: template),
            new StepSpec(TaskType.Sms, 2880, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        c.Time.Now = c.Start.AddMinutes(60);

        // Run 1 does the step and holds its transaction open; run 2 (the same job after a lease expiry) starts meanwhile and must wait
        // on the enrollment row, then find the step already done.
        var job = new ScheduledJobContext(Guid.NewGuid(), c.TenantId, CrmEvents.ProcessStepJob, enrollment.Id, 1, Guid.NewGuid());
        await using var first = TenantScope.Create(Sql, c.TenantId);
        await using var tx = await first.Database.BeginTransactionAsync(Ct);
        await c.Handler.HandleAsync(job, first, Ct);
        await first.SaveChangesAsync(Ct);

        var second = Task.Run(() => RunJobAsync(c, enrollment.Id));
        await Task.Delay(500);
        Assert.False(second.IsCompleted, "the second run must wait for the first one's lock");
        await tx.CommitAsync(Ct);
        await second;

        Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal([c.Start.AddMinutes(2880)], await JobsAsync(c, enrollment.Id));
    }

    [Fact]
    public async Task Enroll_and_stop_endpoints()
    {
        var c = await SetupAsync();
        var (processId, _) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Call, 0, Title: "Call"));
        var lead = await LeadAsync(c);
        var elsewhere = await LeadAsync(c, rooftopId: c.B);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, user.UserId, LeadWrite, c.A);
        var client = user.Client;

        // Stop: reason required; out-of-scope lead 404.
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enrollment/stop", new { reason = " " }), HttpStatusCode.BadRequest);
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{elsewhere.LeadId}/enrollment/stop", new { reason = "x" }), HttpStatusCode.NotFound);
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enrollment/stop", new { reason = "Customer asked" }), HttpStatusCode.NoContent);
        var stopped = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Stopped, "Customer asked"), (stopped.Status, stopped.StopReason));
        Assert.Equal(TaskStatus.Cancelled, Assert.Single(await TasksAsync(c, lead.LeadId)).Status);
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enrollment/stop", new { reason = "again" }), HttpStatusCode.NotFound);

        // Enroll: out-of-scope 404, unknown process 400, then 201, then 409 while active.
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{elsewhere.LeadId}/enroll", new { salesProcessId = processId }), HttpStatusCode.NotFound);
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enroll", new { salesProcessId = Guid.NewGuid() }), HttpStatusCode.BadRequest);
        var enrolled = await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enroll", new { salesProcessId = processId }), HttpStatusCode.Created);
        var active = Assert.Single(await EnrollmentsAsync(c, lead.LeadId), e => e.Status == EnrollmentStatus.Active);
        Assert.Equal(active.Id, enrolled.GetProperty("enrollmentId").GetGuid());
        await JsonAsync(await client.PostAsJsonAsync($"/api/leads/{lead.LeadId}/enroll", new { salesProcessId = processId }), HttpStatusCode.Conflict);
    }

    // ---------------------------------------------------------------- fix round 1

    /// <summary>22:00 New York time on a day 30 days ahead (outside the 08:00-21:00 window), as UTC.</summary>
    private static DateTime LateEveningStart()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var day = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date.AddDays(30);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(day.AddHours(22), zone), DateTimeKind.Utc);
    }

    /// <summary>08:00 New York time on the day after <paramref name="utc"/>'s local day.</summary>
    private static DateTime NextMorning(DateTime utc)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local.Date.AddDays(1).AddHours(8), zone), DateTimeKind.Utc);
    }

    private sealed record JobRow(DateTime DueAt, DateTime? CompletedAt, DateTime? LeaseUntil);

    private async Task<JobRow> JobRowAsync(Ctx c, Guid refId) =>
        Assert.Single((await Db.QueryAsync(Sql.AdminConnectionString,
                "SELECT DueAt, CompletedAt, LeaseUntil FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
                ("@t", c.TenantId), ("@k", CrmEvents.ProcessStepJob), ("@r", refId)))
            .Select(r => new JobRow((DateTime)r[0]!, (DateTime?)r[1], (DateTime?)r[2])));

    [Fact]
    public async Task Early_run_reschedules_the_step()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        var due = c.Start.AddMinutes(1440);

        // The scheduler claimed the job by the database clock and will complete it after this run (simulated: the row is gone); the app
        // clock is a second behind the due time. The run must put the job back at the due time, not drop the cadence.
        await Db.ExecAsync(Sql.AdminConnectionString, "DELETE platform.ScheduledJob WHERE TenantId = @t AND RefId = @r", ("@t", c.TenantId), ("@r", enrollment.Id));
        c.Time.Now = due.AddSeconds(-1);
        await RunJobAsync(c, enrollment.Id);
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        Assert.Equal([due], await JobsAsync(c, enrollment.Id));
        Assert.Equal(due, (await EnrollmentAsync(c, lead.LeadId)).CurrentStepDueAt);
    }

    [Fact]
    public async Task Scheduler_host_keeps_rescheduled_step_jobs()
    {
        var c = await SetupAsync(start: LateEveningStart());
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Sms, 0, Auto: true, TemplateId: template),
            new StepSpec(TaskType.Sms, 600, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        var services = new ServiceCollection();
        services.AddScoped<MessageTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(Sql.AppConnectionString));
        services.AddJobScheduler();
        services.AddSingleton<IScheduledJobHandler>(c.Handler);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var host = new SchedulerHost(provider.GetRequiredService<IServiceScopeFactory>(), Sql.SchedulerConnectionString,
            new SchedulerOptions { BatchSize = 50 }, NullLogger<SchedulerHost>.Instance, TimeProvider.System);

        // The job is due on the database clock (the host claims by it); the app clock says when the step runs.
        async Task RunDueAsync()
        {
            await Db.ExecAsync(Sql.AdminConnectionString,
                "UPDATE platform.ScheduledJob SET DueAt = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE TenantId = @t AND RefId = @r", ("@t", c.TenantId), ("@r", enrollment.Id));
            for (var i = 0; i < 100 && await host.RunOnceAsync(Ct) > 0; i++) { }
        }

        // 1. 22:00: quiet hours. The handler reschedules the step; the host's complete must not erase that schedule.
        var morning = NextMorning(c.Start);
        await RunDueAsync();
        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        Assert.Equal(new JobRow(morning, null, null), await JobRowAsync(c, enrollment.Id));

        // 2. 08:00: the first step sends and the second is scheduled 600 minutes later (spacing kept); again the row survives the host.
        c.Time.Now = morning;
        await RunDueAsync();
        Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal(new JobRow(morning.AddMinutes(600), null, null), await JobRowAsync(c, enrollment.Id));

        // 3. The last step: sent, enrollment completed, and this time the host completes the job.
        c.Time.Now = morning.AddMinutes(600);
        await RunDueAsync();
        Assert.Equal(2, (await OutboundAsync(c, lead.LeadId)).Count);
        Assert.Equal(EnrollmentStatus.Completed, (await EnrollmentAsync(c, lead.LeadId)).Status);
        Assert.NotNull((await JobRowAsync(c, enrollment.Id)).CompletedAt);
    }

    [Fact]
    public async Task Steps_keep_spacing_after_quiet_hours_hold()
    {
        var c = await SetupAsync(start: LateEveningStart());
        var template = await TemplateAsync(c, ContactChannel.Sms);
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Sms, 0, Auto: true, TemplateId: template),
            new StepSpec(TaskType.Sms, 600, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await WrittenSmsConsentAsync(c, lead);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);

        await RunJobAsync(c, enrollment.Id); // 22:00: deferred
        var morning = NextMorning(c.Start);
        Assert.Equal([morning], await JobsAsync(c, enrollment.Id));

        c.Time.Now = morning;
        await RunJobAsync(c, enrollment.Id); // 08:00: first step sends
        Assert.Single(await OutboundAsync(c, lead.LeadId));
        var after = await EnrollmentAsync(c, lead.LeadId);
        // The second step's nominal time (22:00 + 600 min = 08:00) has come; it keeps its 600-minute spacing: 18:00, not 08:00.
        Assert.Equal((steps[1], (DateTime?)morning.AddMinutes(600)), (after.CurrentStepId, after.CurrentStepDueAt));
        Assert.Equal([morning.AddMinutes(600)], await JobsAsync(c, enrollment.Id));
        Assert.Equal(18, TimeZoneInfo.ConvertTimeFromUtc(morning.AddMinutes(600), zone).Hour);

        c.Time.Now = morning.AddMinutes(600);
        await RunJobAsync(c, enrollment.Id);
        Assert.Equal(2, (await OutboundAsync(c, lead.LeadId)).Count);
    }

    [Fact]
    public async Task Reenroll_after_pause_closes_old_tasks()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        var (processId, _) = await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 0, Title: "Call"),
            new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        var paused = await EnrollmentAsync(c, lead.LeadId);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await c.Inbound.HandleSmsAsync(db, c.A, new InboundSms(lead.Phone, c.OurNumber, "Thanks!", "SM" + Guid.NewGuid().ToString("N")), Ct);
        Assert.Equal(EnrollmentStatus.Paused, (await EnrollmentAsync(c, lead.LeadId)).Status);

        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var result = await LeadTransaction.RunAsync(db, t => c.Enrollments.EnrollAsync(db, lead.LeadId, processId, t), Ct);
            Assert.Equal(EnrollOutcome.Enrolled, result.Outcome);
        }

        var all = await EnrollmentsAsync(c, lead.LeadId);
        var old = Assert.Single(all, e => e.Id == paused.Id);
        Assert.Equal((EnrollmentStatus.Stopped, EnrollmentService.ReenrolledReason), (old.Status, old.StopReason));
        var fresh = Assert.Single(all, e => e.Status == EnrollmentStatus.Active);
        Assert.NotNull(fresh.CurrentStepId);
        var tasks = await TasksAsync(c, lead.LeadId);
        Assert.Equal([TaskStatus.Open, TaskStatus.Cancelled], tasks.Select(t => t.Status).Order());
        Assert.Single(await JobsAsync(c, fresh.Id));
    }

    [Fact]
    public async Task Terminal_stop_cancels_paused_enrollment_tasks()
    {
        var c = await SetupAsync();
        var template = await TemplateAsync(c, ContactChannel.Sms);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 0, Title: "Call"),
            new StepSpec(TaskType.Sms, 1440, Auto: true, TemplateId: template));
        var lead = await LeadAsync(c);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            await c.Inbound.HandleSmsAsync(db, c.A, new InboundSms(lead.Phone, c.OurNumber, "Got it", "SM" + Guid.NewGuid().ToString("N")), Ct);
        Assert.Equal(EnrollmentStatus.Paused, (await EnrollmentAsync(c, lead.LeadId)).Status);
        Assert.Equal(TaskStatus.Open, Assert.Single(await TasksAsync(c, lead.LeadId)).Status);

        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            var row = await db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == lead.LeadId);
            var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(c.Time), c.Processor, c.Enrollments, c.Time);
            Assert.Equal(PipelineOutcome.Ok, (await service.ChangeStatusAsync(lead.LeadId, row.RowVersion, LeadStatus.Bad, "Fake", new HashSet<Guid> { c.A }, Ct)).Outcome);
        }

        var stopped = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Stopped, "lead-bad"), (stopped.Status, stopped.StopReason));
        Assert.Equal(TaskStatus.Cancelled, Assert.Single(await TasksAsync(c, lead.LeadId)).Status);
    }

    /// <summary>
    /// R40 Minor 5, made to discriminate (final review): the enroll transaction takes the lead row's UPDLOCK first and enrolls only
    /// after the status change has started. Without the UPDLOCK in <c>ChangeStatusAsync</c> the change reads the lead, finds no
    /// enrollment to stop, then waits only for its UPDATE; the enroll commits an Active enrollment and the lead ends Lost with it. With
    /// the lock the change waits before reading, then sees the enrollment and stops it.
    /// </summary>
    [Fact]
    public async Task Status_change_stops_an_enrollment_committed_while_it_waits()
    {
        var c = await SetupAsync();
        var (processId, _) = await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Call, 0, Title: "Call"));
        var lead = await LeadAsync(c);
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await c.Enrollments.StopAsync(db, lead.LeadId, "test", autoOnly: false, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        var row = await ReadAsync(c.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == lead.LeadId));
        await using var enrolling = TenantScope.Create(Sql, c.TenantId);
        await using var enrollTx = await enrolling.Database.BeginTransactionAsync(Ct);
        // 1. Only the lead row's update lock, as EnrollAsync takes it first; nothing enrolled yet.
        await enrolling.Database.ExecuteSqlAsync($"SELECT TOP (1) 1 FROM crm.Lead WITH (UPDLOCK, ROWLOCK) WHERE Id = {lead.LeadId}", Ct);

        // 2. The status change starts while the lock is held.
        var change = Task.Run(async () =>
        {
            await using var db = TenantScope.Create(Sql, c.TenantId);
            var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(c.Time), c.Processor, c.Enrollments, c.Time);
            return await service.ChangeStatusAsync(lead.LeadId, row.RowVersion, LeadStatus.Lost, "Gone", new HashSet<Guid> { c.A }, Ct);
        });
        await Task.Delay(500);

        // 3. Now the enroll, in the same transaction; saved and committed.
        Assert.Equal(EnrollOutcome.Enrolled, (await c.Enrollments.EnrollAsync(enrolling, lead.LeadId, processId, Ct)).Outcome);
        await enrolling.SaveChangesAsync(Ct);
        await enrollTx.CommitAsync(Ct);
        Assert.Equal(PipelineOutcome.Ok, (await change).Outcome);

        Assert.Equal(LeadStatus.Lost, (await ReadAsync(c.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == lead.LeadId))).Status);
        Assert.DoesNotContain(await EnrollmentsAsync(c, lead.LeadId), e => e.Status is EnrollmentStatus.Active or EnrollmentStatus.Paused);
        Assert.All(await TasksAsync(c, lead.LeadId), t => Assert.Equal(TaskStatus.Cancelled, t.Status));
    }

    // ---------------------------------------------------------------- all-manual enrollments and replies (final review)

    [Fact]
    public async Task Reply_leaves_an_all_manual_enrollment_active()
    {
        var c = await SetupAsync();
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Call, 5, Title: "Call"), new StepSpec(TaskType.Email, 60, Title: "Email"));
        var lead = await LeadAsync(c);
        var before = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Active, (Guid?)null), (before.Status, before.CurrentStepId));

        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Equal(0, await c.Enrollments.StopAsync(db, lead.LeadId, "customer-replied", autoOnly: true, Ct));
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        var after = await EnrollmentAsync(c, lead.LeadId);
        Assert.Equal((EnrollmentStatus.Active, (string?)null), (after.Status, after.StopReason));
        Assert.Empty(await ReadAsync(c.TenantId, db => db.Set<Activity>().AsNoTracking()
            .Where(a => a.LeadId == lead.LeadId && a.Outcome == EnrollmentService.StoppedOutcome).ToListAsync()));
        Assert.All(await TasksAsync(c, lead.LeadId), t => Assert.Equal(TaskStatus.Open, t.Status));

        // A staff or terminal stop still stops it.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Equal(1, await c.Enrollments.StopAsync(db, lead.LeadId, "staff", autoOnly: false, Ct));
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(EnrollmentStatus.Stopped, (await EnrollmentAsync(c, lead.LeadId)).Status);
    }

    // ---------------------------------------------------------------- tasks follow the lead's assignment (final review I4)

    private async Task<PipelineResult> AssignAsync(Ctx c, Guid leadId, Guid userId, Guid? bdc = null)
    {
        var row = await ReadAsync(c.TenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == leadId));
        await using var db = TenantScope.Create(Sql, c.TenantId);
        var service = new LeadService(db, new SqlJobScheduler(db), new LeadIntake(c.Time), c.Processor, c.Enrollments, c.Time);
        return await service.AssignAsync(leadId, row.RowVersion, userId, bdc, new HashSet<Guid> { c.A }, Ct);
    }

    [Fact]
    public async Task Unassigned_enrollment_tasks_follow_the_lead_assignment()
    {
        var c = await SetupAsync(ruleCategory: LeadSourceCategory.Internet);
        await ProcessAsync(c, null, new StepSpec(TaskType.Call, 5, Title: "Call"), new StepSpec(TaskType.Email, 60, Title: "Email"));
        // No rule matches Phone: the lead and its cadence tasks are created unassigned.
        var lead = await LeadAsync(c, LeadSourceCategory.Phone);
        Assert.All(await TasksAsync(c, lead.LeadId), t => Assert.Null(t.AssignedUserId));

        Assert.Equal(PipelineOutcome.Ok, (await AssignAsync(c, lead.LeadId, c.Rep)).Outcome);

        var tasks = await TasksAsync(c, lead.LeadId);
        Assert.Equal(2, tasks.Count);
        Assert.All(tasks, t => Assert.Equal((Guid?)c.Rep, t.AssignedUserId));
    }

    [Fact]
    public async Task Reassignment_moves_the_previous_owners_open_tasks_only()
    {
        var c = await SetupAsync(ruleCategory: LeadSourceCategory.Internet);
        await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Call, 5, Title: "Call"), new StepSpec(TaskType.Email, 60, Title: "Email"), new StepSpec(TaskType.Call, 120, Title: "Again"));
        var lead = await LeadAsync(c);
        var tasks = await TasksAsync(c, lead.LeadId);
        Assert.All(tasks, t => Assert.Equal((Guid?)c.Rep, t.AssignedUserId));
        var other = await UserAsync(c.TenantId, c.A, "Other");
        var next = await UserAsync(c.TenantId, c.A, "Next");
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            // One task was handed to someone else; one is already done.
            await db.Set<CrmTask>().Where(t => t.Id == tasks[1].Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.AssignedUserId, (Guid?)other));
            await db.Set<CrmTask>().Where(t => t.Id == tasks[2].Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, TaskStatus.Completed));
        }

        Assert.Equal(PipelineOutcome.Ok, (await AssignAsync(c, lead.LeadId, next)).Outcome);

        var after = (await TasksAsync(c, lead.LeadId)).ToDictionary(t => t.Id);
        Assert.Equal((Guid?)next, after[tasks[0].Id].AssignedUserId);
        Assert.Equal((Guid?)other, after[tasks[1].Id].AssignedUserId);
        Assert.Equal((Guid?)c.Rep, after[tasks[2].Id].AssignedUserId);

        // A BDC-only change (same salesperson) moves nothing.
        Assert.Equal(PipelineOutcome.Ok, (await AssignAsync(c, lead.LeadId, next, c.Bdc)).Outcome);
        Assert.Equal((Guid?)next, (await TasksAsync(c, lead.LeadId)).Single(t => t.Id == tasks[0].Id).AssignedUserId);
    }

    // ---------------------------------------------------------------- automated email footer (final review I3)

    [Fact]
    public async Task Cadence_email_has_unsubscribe_footer_and_headers()
    {
        var c = await SetupAsync();
        var email = await TemplateAsync(c, ContactChannel.Email);
        await ProcessAsync(c, LeadSourceCategory.Internet, new StepSpec(TaskType.Email, 60, Auto: true, TemplateId: email));
        var lead = await LeadAsync(c);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        c.Time.Now = c.Start.AddMinutes(60);
        await RunJobAsync(c, enrollment.Id);

        var sent = Assert.Single(await OutboundAsync(c, lead.LeadId));
        Assert.Equal((lead.Email, MessagePurpose.Automated), (sent.ToAddress, sent.Purpose));
        Assert.StartsWith(ApiFactory.UnsubscribePublicBaseUrl + "/u/v1.", sent.ListUnsubscribeUrl, StringComparison.Ordinal);
        Assert.Contains(sent.ListUnsubscribeUrl!, sent.Body, StringComparison.Ordinal);
        Assert.Contains(PostalAddress, sent.Body, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(sent.Body, "Unsubscribe</a>"));
        var emailId = await ReadAsync(c.TenantId, db => db.Set<CustomerEmail>().Where(e => e.CustomerId == lead.CustomerId && e.Address == lead.Email).Select(e => e.Id).SingleAsync());
        Assert.True(Tokens().TryVerify(sent.ListUnsubscribeUrl![(ApiFactory.UnsubscribePublicBaseUrl.Length + 3)..], out var tenantId, out var verified));
        Assert.Equal((c.TenantId, emailId), (tenantId, verified));
        // The RFC 8058 headers go out with it.
        var headers = MessageService.EmailHeaders(sent)!;
        Assert.Equal("<" + sent.ListUnsubscribeUrl + ">", headers[MessageService.ListUnsubscribeHeader]);
        Assert.Equal(MessageService.ListUnsubscribeOneClick, headers[MessageService.ListUnsubscribePostHeader]);
    }

    [Theory]
    [InlineData(false, true, EmailFooter.PostalAddressMissing)]
    [InlineData(true, false, EmailFooter.UnsubscribeKeyMissing)]
    public async Task Cadence_email_without_postal_address_or_key_is_skipped_with_note(bool postalAddress, bool key, string reason)
    {
        var c = await SetupAsync(postalAddress: postalAddress, unsubscribeKey: key);
        var email = await TemplateAsync(c, ContactChannel.Email);
        var sms = await TemplateAsync(c, ContactChannel.Sms);
        var (_, steps) = await ProcessAsync(c, LeadSourceCategory.Internet,
            new StepSpec(TaskType.Email, 60, Auto: true, TemplateId: email),
            new StepSpec(TaskType.Sms, 120, Auto: true, TemplateId: sms));
        var lead = await LeadAsync(c);
        var enrollment = await EnrollmentAsync(c, lead.LeadId);

        c.Time.Now = c.Start.AddMinutes(60);
        await RunJobAsync(c, enrollment.Id);

        Assert.Empty(await OutboundAsync(c, lead.LeadId));
        var note = Assert.Single(await SkipNotesAsync(c, lead.LeadId));
        Assert.Contains(reason, note.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(lead.Email, note.Body, StringComparison.Ordinal);
        Assert.Equal(steps[1], (await EnrollmentAsync(c, lead.LeadId)).CurrentStepId);
    }

    [Fact]
    public async Task Active_process_with_auto_email_step_needs_postal_address()
    {
        var c = await SetupAsync();
        var email = await TemplateAsync(c, ContactChannel.Email);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, user.UserId, Configure, c.A, c.B);
        object Body(bool active) => new
        {
            name = "Email cadence", isActive = active,
            steps = new[] { new { sequence = 1, stepType = "Email", offsetMinutes = 60, autoSend = true, messageTemplateId = email } },
        };

        // No PostalAddress setting anywhere: an active process with an auto-send email step is refused, naming the setting.
        var refused = await JsonAsync(await user.Client.PostAsJsonAsync("/api/crm/sales-processes", Body(true)), HttpStatusCode.BadRequest);
        Assert.Equal(ErrorBase + "validation-failed", refused.GetProperty("type").GetString());
        Assert.Contains(EmailFooter.PostalAddressKey, refused.GetProperty("errors").GetProperty("postalAddress").GetString(), StringComparison.Ordinal);

        // An inactive one may be saved; enabling it later is checked the same way.
        var created = await JsonAsync(await user.Client.PostAsJsonAsync("/api/crm/sales-processes", Body(false)), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var get = await user.Client.GetAsync($"/api/crm/sales-processes/{id}");
        var enable = new HttpRequestMessage(HttpMethod.Put, $"/api/crm/sales-processes/{id}") { Content = JsonContent.Create(Body(true)) };
        enable.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.Tag);
        var enableRefused = await JsonAsync(await user.Client.SendAsync(enable), HttpStatusCode.BadRequest);
        Assert.True(enableRefused.GetProperty("errors").TryGetProperty("postalAddress", out _));

        // Rooftop B has its own address; A gets the tenant's: then every rooftop has one.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            db.Add(new TenantSetting { TenantId = c.TenantId, RooftopId = c.B, Key = EmailFooter.PostalAddressKey, Value = "2 Side St" });
            await db.SaveChangesAsync();
        }

        var stillRefused = await JsonAsync(await user.Client.PostAsJsonAsync("/api/crm/sales-processes", Body(true)), HttpStatusCode.BadRequest);
        Assert.True(stillRefused.GetProperty("errors").TryGetProperty("postalAddress", out _));
        await using (var db = TenantScope.Create(Sql, c.TenantId))
        {
            db.Add(new TenantSetting { TenantId = c.TenantId, Key = EmailFooter.PostalAddressKey, Value = PostalAddress });
            await db.SaveChangesAsync();
        }

        await _api.Services.GetRequiredService<ITenantSettingsCache>().InvalidateAsync(c.TenantId, Ct);
        await JsonAsync(await user.Client.PostAsJsonAsync("/api/crm/sales-processes", Body(true)), HttpStatusCode.Created);
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
