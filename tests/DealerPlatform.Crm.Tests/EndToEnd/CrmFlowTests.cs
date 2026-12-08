using System.Collections.Concurrent;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Workers;
using DealerPlatform.Workers.Handlers;
using DealerPlatform.Workers.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DealerPlatform.Crm.Tests.EndToEnd;

/// <summary>
/// Plan 3 Task 18: the CRM flows end to end, in-process over this assembly's containers. The real API host (<see cref="ApiFactory"/>:
/// public intake, signed webhooks, staff endpoints, the notifications hub) and the real Workers host (<see cref="WorkersHost.CreateBuilder"/>:
/// outbox relay as dp_relay, <c>ConsumerHost</c> with the CRM consumers, <c>SchedulerHost</c> claiming as dp_scheduler, the SignalR Redis
/// backplane). Only the SMS and email providers are replaced, by recorders, so the tests can see what would have left the building.
/// <para>
/// Waiting: never a fixed sleep for something to happen. Each wait polls a condition against a deadline and reports what it saw on
/// timeout. "Receives nothing" is proved with a later marker event for the same client (events are relayed and consumed in order) plus a
/// short grace for backplane reordering, as Platform.Tests' EndToEndTests does. Every Workers host is stopped (bounded) and disposed.
/// </para>
/// <para>
/// The Workers host relays every undispatched outbox row and claims every due job in the shared database, including rows other tests in
/// this assembly left behind. <see cref="StartWorkersAsync"/> therefore waits for that backlog to drain before a test starts its clock.
/// </para>
/// </summary>
[Collection("platform")]
public sealed class CrmFlowTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly TimeSpan AlertWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FlowTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);
    private static readonly string[] CrmQueues = ["dp.crm-leads", "dp.crm-messages", "dp.crm-system-sms", "dp.realtime"];

    private readonly ApiFactory _api = new(platform);
    private readonly CapturingLoggerProvider _workerLogs = new();
    private readonly RecordingSms _sms = new();
    private readonly RecordingEmail _email = new();
    private readonly List<IHost> _hosts = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Stops and disposes every host and the API even when one of them throws; the failures are rethrown together at the end.</summary>
    public async Task DisposeAsync()
    {
        var failures = new List<Exception>();
        foreach (var host in _hosts.ToList())
        {
            try
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await host.StopAsync(stop.Token);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
            finally
            {
                try
                {
                    host.Dispose();
                }
                catch (Exception e)
                {
                    failures.Add(e);
                }
            }
        }

        _hosts.Clear();
        try
        {
            await _api.DisposeAsync();
        }
        catch (Exception e)
        {
            failures.Add(e);
        }

        if (failures.Count > 0)
            throw new AggregateException("Disposing the end-to-end hosts failed.", failures);
    }

    // ---------------------------------------------------------------- doubles

    private sealed class RecordingSms : ISmsProvider
    {
        public ConcurrentQueue<OutboundSms> Sent { get; } = new();

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Sent.Enqueue(sms);
            return Task.FromResult(new ProviderSendResult("SM" + Guid.NewGuid().ToString("N")));
        }
    }

    private sealed class RecordingEmail : IEmailProvider
    {
        public ConcurrentQueue<OutboundEmail> Sent { get; } = new();

        public Task<ProviderSendResult> SendAsync(DealerPlatform.Crm.Messaging.Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
        {
            Sent.Enqueue(email);
            return Task.FromResult(new ProviderSendResult("EM" + Guid.NewGuid().ToString("N")));
        }
    }

    // ---------------------------------------------------------------- hosts

    /// <summary>The Workers host on this assembly's containers and the API factory's Redis environment (the backplane prefix must match).</summary>
    private IHost BuildWorkers()
    {
        var builder = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = ApiFactory.UnsubscribePublicBaseUrl,
            ["ConnectionStrings:App"] = Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = Sql.SchedulerConnectionString,
            // Plan 4 Task 8: required outside Development (the third-party consent kill switch ends entitlements on it, as dp_killswitch).
            ["ConnectionStrings:KillSwitch"] = Sql.KillSwitchConnectionString,
            // Plan 4 Task 15: outside Development the Workers choose their KEK at startup, as the API does (the run's test KEK, explicitly allowed).
            ["Security:Kek:Provider"] = "Local",
            ["Security:AllowLocalKek"] = "true",
            ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["RabbitMq:ClientName"] = "crm-e2e-" + Guid.NewGuid().ToString("N")[..8],
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = _api.RedisEnvironment,
            ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
            ["OutboxRelay:PollInterval"] = "00:00:00.200",
            ["Scheduler:PollInterval"] = "00:00:00.200",
            // Plan 4 Task 6: this host runs as Production (no environment set), where a tenant without connections is blocked; the kill
            // switch sends through the (replaced) Logging providers instead.
            ["Crm:Messaging:ForceLogging"] = "true",
        });
        builder.Logging.AddProvider(_workerLogs);
        builder.Services.Replace(ServiceDescriptor.Singleton<ISmsProvider>(_sms));
        builder.Services.Replace(ServiceDescriptor.Singleton<IEmailProvider>(_email));
        var host = builder.Build();
        _hosts.Add(host);
        return host;
    }

    /// <summary>Starts a Workers host, waits until every CRM queue has a consumer, then until the shared backlog has drained.</summary>
    private async Task<IHost> StartWorkersAsync()
    {
        var host = BuildWorkers();
        await host.StartAsync();
        await WaitForConsumersAsync(minimum: 1);
        await DrainAsync();
        return host;
    }

    /// <summary>Stops <paramref name="host"/> within 15 s and disposes it.</summary>
    private async Task<TimeSpan> StopWorkersAsync(IHost host)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await host.StopAsync(stop.Token);
            return clock.Elapsed;
        }
        finally
        {
            _hosts.Remove(host);
            host.Dispose();
        }
    }

    private async Task<Dictionary<string, (uint Messages, uint Consumers)>> QueuesAsync()
    {
        var factory = new ConnectionFactory { Uri = new Uri(platform.Rabbit.AmqpUri) };
        await using var connection = await factory.CreateConnectionAsync();
        var result = new Dictionary<string, (uint, uint)>();
        foreach (var queue in CrmQueues)
        {
            try
            {
                await using var channel = await connection.CreateChannelAsync();
                var ok = await channel.QueueDeclarePassiveAsync(queue);
                result[queue] = (ok.MessageCount, ok.ConsumerCount);
            }
            catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
            {
                result[queue] = (0, 0); // not declared yet
            }
        }

        return result;
    }

    /// <summary>Every CRM queue has at least <paramref name="minimum"/> consumers (or, with <paramref name="exactly"/>, exactly that many).</summary>
    private async Task WaitForConsumersAsync(uint minimum = 0, uint? exactly = null)
    {
        var last = new Dictionary<string, (uint Messages, uint Consumers)>();
        await WaitUntilAsync(async () =>
        {
            last = await QueuesAsync();
            return last.Values.All(q => exactly is { } n ? q.Consumers == n : q.Consumers >= minimum);
        }, TimeSpan.FromSeconds(15), () => "consumers: " + string.Join(", ", last.Select(q => $"{q.Key}={q.Value.Consumers}")));
    }

    /// <summary>No undispatched outbox row and no ready message on a CRM queue, twice in a row.</summary>
    private async Task DrainAsync()
    {
        var quiet = 0;
        var undispatched = 0;
        var last = new Dictionary<string, (uint Messages, uint Consumers)>();
        await WaitUntilAsync(async () =>
        {
            undispatched = (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT COUNT(*) FROM platform.OutboxMessage WHERE DispatchedAt IS NULL AND PoisonedAt IS NULL"))!;
            last = await QueuesAsync();
            quiet = undispatched == 0 && last.Values.All(q => q.Messages == 0) ? quiet + 1 : 0;
            return quiet >= 2;
        }, FlowTimeout, () => $"backlog: {undispatched} undispatched; " + string.Join(", ", last.Select(q => $"{q.Key}={q.Value.Messages}")));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<string> describe)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            if (deadline.Elapsed > timeout)
                throw new TimeoutException($"Not reached within {timeout}: {describe()}");
            await Task.Delay(100);
        }
    }

    /// <summary>Polls <paramref name="read"/> until it returns a value.</summary>
    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> read, TimeSpan timeout, string what) where T : class
    {
        T? value = null;
        await WaitUntilAsync(async () => (value = await read()) is not null, timeout, () => what);
        return value!;
    }

    // ---------------------------------------------------------------- data

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    /// <summary>"+15552345678" as a provider might type it: "(555) 234-5678".</summary>
    private static string Reformatted(string e164) => $"({e164[2..5]}) {e164[5..8]}-{e164[8..]}";

    private static string Adf(string first, string last, string phone, string? email = null) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <adf><prospect>
        <requestdate>{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</requestdate>
        <vehicle interest="buy" status="new"><year>2026</year><make>Hondo</make><model>Civix</model></vehicle>
        <customer><contact><name part="first">{first}</name><name part="last">{last}</name><phone type="voice">{phone}</phone>{(email is null ? "" : $"<email>{email}</email>")}</contact></customer>
        <provider><name>AutoTrader</name></provider>
        </prospect></adf>
        """;

    private async Task<string> AdfTokenAsync(Guid tenantId, Guid rooftopId)
    {
        var token = Guid.NewGuid().ToString("N");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Webhook", token, "leads");
        return token;
    }

    private async Task<HttpResponseMessage> PostAdfAsync(string token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/intake/adf/{token}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml"),
        };
        return await _api.NewClient().SendAsync(request);
    }

    /// <summary>The provider's inbound SMS: signed body, <c>X-DP-Signature</c> = hex HMAC-SHA256 of the raw body.</summary>
    private async Task<HttpResponseMessage> PostInboundSmsAsync(string from, string to, string body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { from, to, body, providerMessageId = "SM" + Guid.NewGuid().ToString("N") });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/sms/inbound") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-DP-Signature",
            Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFactory.WebhookSigningKey), bytes)));
        return await _api.NewClient().SendAsync(request);
    }

    private async Task<Guid> UserAsync(Guid tenantId, Guid rooftopId, string name, UserStatus status = UserStatus.Active)
    {
        var id = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new User { Id = id, TenantId = tenantId, Email = $"u{Guid.NewGuid():N}@example.test", DisplayName = name, Status = status });
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, tenantId, id, ["lead.write"], rooftopId);
        return id;
    }

    /// <summary>A round-robin rule at <paramref name="rooftopId"/> (any source category) over a team of <paramref name="members"/>.</summary>
    private async Task RuleAsync(Guid tenantId, Guid rooftopId, params Guid[] members)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var team = new Team { TenantId = tenantId, Name = "Sales " + Guid.NewGuid().ToString("N")[..8], RooftopId = rooftopId };
        db.Add(team);
        foreach (var member in members)
            db.Add(new TeamMember { TenantId = tenantId, TeamId = team.Id, UserId = member });
        db.Add(new LeadRoutingRule { TenantId = tenantId, RooftopId = rooftopId, Priority = 1, TeamId = team.Id, IsActive = true });
        await db.SaveChangesAsync();
    }

    /// <summary>The fallback (any source category) sales process with one step.</summary>
    private async Task<Guid> ProcessAsync(Guid tenantId, SalesProcessStep step)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var process = new SalesProcess { TenantId = tenantId, Name = "E2E " + Guid.NewGuid().ToString("N")[..6] };
        db.Add(process);
        step.TenantId = tenantId;
        step.SalesProcessId = process.Id;
        step.Sequence = 1;
        db.Add(step);
        await db.SaveChangesAsync();
        return step.Id;
    }

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<DealerPlatform.Data.PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    /// <summary>As the API does: the tenant's dp_app context enqueues in its transaction and commits.</summary>
    private async Task EnqueueAsync(Guid tenantId, string routingKey, object payload)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Outbox.Enqueue(routingKey, payload);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static Func<Notification, bool> LeadEvent(string type, Guid? leadId = null) =>
        n => n.Type == type && (leadId is null || n.Guid("leadId") == leadId);

    private List<CapturedLog> WorkerErrors(Guid tenantId) =>
        [.. _workerLogs.Entries.Where(e => e.Level >= LogLevel.Error && Equals(e.Scope("TenantId"), tenantId))];

    // ---------------------------------------------------------------- tests

    /// <summary>
    /// POST ADF → 202 → relay → <c>crm-leads</c> → the existing customer matched by a reformatted phone → round-robin assignment (a disabled
    /// member skipped) → process task created → the assignee's SignalR client receives <c>assigned</c> within 10 s; another tenant's
    /// client receives nothing.
    /// </summary>
    [Fact]
    public async Task Adf_post_to_assigned_alert_end_to_end()
    {
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(Sql, "E2E Adf " + Guid.NewGuid().ToString("N")[..8]);
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [rooftopId]);
        var (otherTenantId, _) = await TestData.SeedTenantAsync(Sql, "E2E Other " + Guid.NewGuid().ToString("N")[..8]);
        var token = await AdfTokenAsync(tenantId, rooftopId);
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", phones: [phone]);
        var stepId = await ProcessAsync(tenantId, new SalesProcessStep { StepType = TaskType.Call, OffsetMinutes = 5, Title = "Call the new lead" });

        var rep = await RealtimeClients.SignInAsync(_api, Sql, tenantId);
        var other = await RealtimeClients.SignInAsync(_api, Sql, otherTenantId);
        await CrmTestData.GrantAsync(Sql, tenantId, rep.UserId, ["lead.write"], rooftopId);
        var disabled = await UserAsync(tenantId, rooftopId, "Former rep", UserStatus.Disabled);
        await RuleAsync(tenantId, rooftopId, disabled, rep.UserId);

        await using var repClient = await RealtimeClients.ConnectAsync(_api, rep.Cookies);
        await using var otherClient = await RealtimeClients.ConnectAsync(_api, other.Cookies);
        await RealtimeClients.WaitForGroupsAsync(platform,
            NotificationsHub.TenantGroup(tenantId), NotificationsHub.UserGroup(rep.UserId),
            NotificationsHub.TenantGroup(otherTenantId), NotificationsHub.UserGroup(other.UserId));
        await StartWorkersAsync();

        var clock = Stopwatch.StartNew();
        var accepted = await JsonAsync(await PostAdfAsync(token, Adf("Pat", "Zebulon", Reformatted(phone))), HttpStatusCode.Accepted);
        var assigned = await repClient.WaitForAssignedAsync(LeadEvent(CrmEvents.LeadAssigned), AlertWindow);
        Assert.True(clock.Elapsed < AlertWindow, $"the assignee was alerted after {clock.Elapsed}");
        var leadId = assigned.Guid("leadId")!.Value;
        Assert.Equal(rep.UserId, assigned.Guid("assignedUserId"));

        // The lead: from the stored raw payload, matched to the existing customer (no second customer, no second phone), assigned to the
        // eligible member, with its process task.
        var lead = await ReadAsync(tenantId, db => db.Set<Lead>().AsNoTracking().SingleAsync(l => l.Id == leadId));
        Assert.Equal((accepted.GetProperty("rawPayloadId").GetGuid(), customerId, (Guid?)rep.UserId, rooftopId),
            (lead.RawPayloadId!.Value, lead.CustomerId, lead.AssignedUserId, lead.RooftopId));
        Assert.Equal(1, await ReadAsync(tenantId, db => db.Set<Customer>().CountAsync()));
        Assert.Equal([phone], await ReadAsync(tenantId, db => db.Set<CustomerPhone>().Select(p => p.Number).ToListAsync()));
        var task = Assert.Single(await ReadAsync(tenantId, db => db.Set<CrmTask>().AsNoTracking().Where(t => t.LeadId == leadId).ToListAsync()));
        Assert.Equal((stepId, (Guid?)rep.UserId, customerId), (task.ProcessStepId, task.AssignedUserId, task.CustomerId));
        // The tenant-wide notify for the same lead carries identifiers only.
        var notify = await repClient.WaitForAsync(LeadEvent(CrmEvents.LeadAssigned, leadId), AlertWindow);
        Assert.False(notify.Payload.TryGetProperty("phone", out _));

        // The other tenant: a marker for it, consumed after the lead's events, arrives; nothing else does.
        var marker = Guid.NewGuid();
        await EnqueueAsync(otherTenantId, CrmEvents.LeadCreated, new { leadId = marker });
        await otherClient.WaitForAsync(LeadEvent(CrmEvents.LeadCreated, marker), AlertWindow);
        await Task.Delay(Grace);
        Assert.Equal([marker], otherClient.Received.Select(n => n.Guid("leadId")!.Value).ToArray());
        Assert.Empty(otherClient.Assigned);
        Assert.DoesNotContain(repClient.Received, n => n.Guid("leadId") == marker);
        Assert.Single(repClient.Assigned, n => n.Guid("leadId") == leadId);
        Assert.Empty(WorkerErrors(tenantId));
    }

    /// <summary>
    /// A customer with written SMS consent replies STOP through the signed SMS webhook. Their next lead (ADF, through the Workers) enrolls in
    /// a process whose first step is an automated SMS due at once; the real scheduler runs it and the consent gate refuses it: nothing
    /// reaches the SMS provider but the opt-out confirmation, and the step is skipped with the reason.
    /// </summary>
    [Fact]
    public async Task Stop_reply_blocks_next_auto_sms_end_to_end()
    {
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(Sql, "E2E Stop " + Guid.NewGuid().ToString("N")[..8]);
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [rooftopId]);
        var ours = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Sms", ours, "crm");
        var token = await AdfTokenAsync(tenantId, rooftopId);
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", phones: [phone]);
        var marker = "auto-" + Guid.NewGuid().ToString("N")[..12];
        Guid templateId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            // Required before any message is sent: quiet hours are computed in the rooftop's zone (a missing zone fails the job, by design).
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = "Eastern Standard Time" });
            var template = new MessageTemplate { TenantId = tenantId, Name = "Auto " + marker, Channel = ContactChannel.Sms, Body = "Hi {{customer.firstName}} " + marker };
            db.Add(template);
            // Without the STOP this consent would let the step through (or hold it for quiet hours): written, with evidence.
            db.Add(new ContactConsent
            {
                TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
                Source = "web-form", CapturedAt = DateTime.UtcNow.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:" + Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
            templateId = template.Id;
        }

        await ProcessAsync(tenantId, new SalesProcessStep { StepType = TaskType.Sms, OffsetMinutes = 0, AutoSend = true, MessageTemplateId = templateId });
        await RuleAsync(tenantId, rooftopId, await UserAsync(tenantId, rooftopId, "Rep"));
        await StartWorkersAsync();

        // 1. STOP, typed by the customer, through the provider's signed webhook.
        Assert.Equal(HttpStatusCode.Accepted, (await PostInboundSmsAsync(phone, ours, "Stop")).StatusCode);
        var latest = await ReadAsync(tenantId, db => db.Set<ContactConsent>().AsNoTracking()
            .Where(c => c.Channel == ContactChannel.Sms && c.ContactPoint == phone).OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.CreatedAt).FirstAsync());
        Assert.Equal(ConsentStatus.OptOut, latest.Status);
        // The confirmation goes out through crm-system-sms (the only SMS the customer gets from now on).
        var confirmation = await WaitForAsync(() => Task.FromResult(_sms.Sent.FirstOrDefault(s => s.To == phone)), FlowTimeout, "the opt-out confirmation");
        Assert.Equal(ours, confirmation.From);

        // 2. A new lead for the same customer: enrolled, and its automated SMS step is due now.
        await JsonAsync(await PostAdfAsync(token, Adf("Pat", "Zebulon", Reformatted(phone))), HttpStatusCode.Accepted);
        Guid? leadId = null;
        await WaitUntilAsync(async () => (leadId = await ReadAsync(tenantId, db =>
            db.Set<Lead>().Where(l => l.CustomerId == customerId).Select(l => (Guid?)l.Id).FirstOrDefaultAsync())) is not null, FlowTimeout, () => "the lead");

        // 3. The scheduler runs the step; the consent gate refuses it.
        var skipped = await WaitForAsync(() => ReadAsync(tenantId, db => db.Set<Activity>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.LeadId == leadId && a.Outcome == ProcessStepJobHandler.SkippedOutcome)), FlowTimeout, "the skipped step note");
        Assert.Contains(ConsentPolicy.SmsNoOptIn, skipped.Body, StringComparison.Ordinal);
        Assert.Equal(EnrollmentStatus.Completed, await ReadAsync(tenantId, db => db.Set<ProcessEnrollment>().Where(e => e.LeadId == leadId).Select(e => e.Status).SingleAsync()));
        Assert.Empty(await ReadAsync(tenantId, db => db.Set<Message>().Where(m => m.LeadId == leadId && m.Direction == Direction.Outbound).ToListAsync()));
        Assert.DoesNotContain(_sms.Sent, s => s.Body.Contains(marker, StringComparison.Ordinal));
        Assert.Single(_sms.Sent, s => s.To == phone);
        Assert.Empty(WorkerErrors(tenantId));
    }

    /// <summary>
    /// An appointment booked through the staff API schedules its reminder job (<c>AppointmentReminderHours</c> = 1, start one hour and
    /// 15 seconds away); the real <c>SchedulerHost</c> claims it when due, the handler queues the email and <c>crm-messages</c> sends it.
    /// </summary>
    [Fact]
    public async Task Appointment_reminder_fires_through_scheduler_end_to_end()
    {
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(Sql, "E2E Appt " + Guid.NewGuid().ToString("N")[..8]);
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [rooftopId]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = "Eastern Standard Time" });
            db.Add(new TenantSetting { TenantId = tenantId, Key = AppointmentService.ReminderHoursKey, Value = "1" });
            await db.SaveChangesAsync();
        }

        var sender = $"crm-{Guid.NewGuid():N}@dealer.example";
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopId, "Email", sender, "crm");
        var email = $"pat{Guid.NewGuid():N}@customer.example";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", emails: [email]);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, ["lead.read", "appointment.write"], rooftopId);
        await StartWorkersAsync();

        var start = DateTime.UtcNow.AddHours(1).AddSeconds(15);
        var created = await JsonAsync(await user.Client.PostAsJsonAsync("/api/appointments", new
        {
            rooftopId, customerId, type = "Sales", scheduledStart = start, scheduledEnd = start.AddHours(1), notes = "Test drive",
        }), HttpStatusCode.Created);
        var appointmentId = created.GetProperty("id").GetGuid();
        var due = await ReadAsync(tenantId, db => db.Set<Appointment>().Where(a => a.Id == appointmentId).Select(a => a.ReminderDueAt).SingleAsync());
        Assert.NotNull(due);
        Assert.True(due > DateTime.UtcNow.AddSeconds(-1), "the reminder must not be due before the scheduler can see it");
        Assert.DoesNotContain(_email.Sent, e => e.To == email);

        var reminder = await WaitForAsync(() => Task.FromResult(_email.Sent.FirstOrDefault(e => e.To == email)), FlowTimeout, "the reminder email");
        Assert.Equal(sender, reminder.From);
        Assert.True(DateTime.UtcNow >= due!.Value.AddSeconds(-1), "the reminder went out before it was due");
        var row = await ReadAsync(tenantId, db => db.Set<Appointment>().AsNoTracking().SingleAsync(a => a.Id == appointmentId));
        Assert.NotNull(row.ReminderSentAt);
        var message = Assert.Single(await ReadAsync(tenantId, db => db.Set<Message>().AsNoTracking().Where(m => m.Direction == Direction.Outbound).ToListAsync()));
        Assert.Equal((email, sender, (bool?)false), (message.ToAddress, message.FromAddress, (bool?)message.CountsAsResponse));
        await WaitUntilAsync(async () => await ReadAsync(tenantId, db => db.Set<Message>().AnyAsync(m => m.Id == message.Id && m.DeliveryStatus == DeliveryStatus.Sent)),
            FlowTimeout, () => "the message marked sent");
        // The job is settled: completed, not retried.
        await WaitUntilAsync(async () => await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT CompletedAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
                ("@t", tenantId), ("@k", CrmEvents.AppointmentReminderJob), ("@r", appointmentId)) is DateTime,
            FlowTimeout, () => "the reminder job completed");
        Assert.Single(_email.Sent, e => e.To == email);
        Assert.Empty(WorkerErrors(tenantId));
    }

    /// <summary>
    /// The Workers host as deployed: the brief's handlers and job kinds are registered and the relay, consumers and scheduler run (an event
    /// is relayed and consumed into the inbox; a due job is claimed and completed), then the host stops within 15 s and leaves no consumer.
    /// </summary>
    [Fact]
    public async Task Workers_host_runs_consumers_and_scheduler_and_stops_cleanly()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "E2E Host " + Guid.NewGuid().ToString("N")[..8]);
        var host = BuildWorkers();

        var hosted = host.Services.GetServices<IHostedService>().ToList();
        Assert.Single(hosted.OfType<OutboxRelay>());
        Assert.Single(hosted.OfType<ConsumerHost>());
        Assert.Single(hosted.OfType<SchedulerHost>());
        var consumers = host.Services.GetServices<IIntegrationEventHandler>().ToList();
        Assert.Single(consumers.OfType<LeadReceivedHandler>());
        Assert.Single(consumers.OfType<MessageQueuedHandler>());
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(tenantId, Guid.NewGuid());
            var kinds = scope.ServiceProvider.GetServices<IScheduledJobHandler>().Select(h => h.Kind).ToHashSet(StringComparer.Ordinal);
            Assert.Superset(new HashSet<string>(StringComparer.Ordinal)
            {
                CrmEvents.FirstResponseDueJob, CrmEvents.ProcessStepJob, CrmEvents.MessageSendJob, CrmEvents.AppointmentReminderJob, CrmEvents.CampaignSendJob,
            }, kinds);
        }

        await host.StartAsync();
        await WaitForConsumersAsync(minimum: 1);
        await DrainAsync();

        // Relay → RabbitMQ → crm-messages: the message id names no message, so the handler skips it; the inbox records the delivery.
        var messageId = Guid.NewGuid();
        await EnqueueAsync(tenantId, CrmEvents.MessageQueued, new MessageQueuedEvent(messageId));
        await WaitUntilAsync(async () => await ReadAsync(tenantId, db => db.Set<InboxMessage>().AnyAsync(i => i.Consumer == "crm-messages")),
            FlowTimeout, () => "the crm-messages inbox row");

        // SchedulerHost (dp_scheduler) claims a due job and runs its handler as the tenant (dp_app); the lead does not exist, so it is a no-op.
        var refId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.FirstResponseDueJob, refId, DateTime.UtcNow.AddSeconds(-1), default);
            await tx.CommitAsync();
        }

        await WaitUntilAsync(async () => await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT CompletedAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r",
                ("@t", tenantId), ("@k", CrmEvents.FirstResponseDueJob), ("@r", refId)) is DateTime,
            FlowTimeout, () => "the scheduled job completed");

        var stopped = await StopWorkersAsync(host);
        Assert.True(stopped < TimeSpan.FromSeconds(15), $"stop took {stopped}");
        await WaitForConsumersAsync(exactly: 0);
        Assert.Empty(WorkerErrors(tenantId));
        // Nothing failed at host level (errors outside any tenant's scope); a parked message belongs to the message, not the host.
        var hostErrors = _workerLogs.Entries.Where(e => e.Level >= LogLevel.Error && e.Scope("TenantId") is null
            && !e.Message.StartsWith("MessageParked", StringComparison.Ordinal)).ToList();
        Assert.True(hostErrors.Count == 0, string.Join("\n", hostErrors.Select(e => e.Category + ": " + e.Message + " " + e.Exception)));
    }
}
