using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Tests.Onboarding;

/// <summary>
/// Plan 4 Task 13 (spec 7.7/7.8): SendGrid onboarding provisioning through the ops actions, against the stateful
/// <see cref="FakeSendGridProvisioning"/> and <see cref="FakeDnsZone"/> (no live calls): the subuser and its scoped key, the per-dealer
/// authenticated subdomain (CNAMEs in the platform zone, only under the tenant's own names), the signed event webhook (key rotation keeps the
/// previous key for 24 h), the test send, dealer-owned domains and the From address; idempotent creates (look up before create, unknown outcomes
/// never retried blind). Every key, IP and domain here is obviously fake (TEST-NET IPs, <c>.example</c> names).
/// </summary>
[Collection("platform")]
public sealed class SendGridProvisioningTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ProvisioningFailed = "https://dealer-platform/errors/provisioning-failed";
    private const string OutOfOrder = "https://dealer-platform/errors/onboarding-out-of-order";
    private const string Parent = FakeDnsZone.DefaultZone;
    private const string Ip = "192.0.2.10";

    private readonly ApiFactory _api = new(platform);
    private readonly List<WebApplicationFactory<ApiEntryPoint>> _hosts = [];
    private readonly List<string> _seen = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync()
    {
        var now = _api.Time.GetUtcNow().UtcDateTime;
        _api.Time.Advance(now.Date.AddDays(1).AddHours(17) - now);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        await _api.DisposeAsync();
    }

    private sealed record Host(
        WebApplicationFactory<ApiEntryPoint> App, FakeSendGrid Fake, FakeSendGridProvisioning SendGrid, FakeDnsZone Dns, FakeDmarcChecker Dmarc, Operator Op)
    {
        public IServiceProvider Services => App.Services;
    }

    /// <summary>The API with SendGrid answered by a fresh fake and the platform zone by a fresh fake (each setting can be left out).</summary>
    private async Task<Host> HostAsync(bool dns = true, bool ips = true, bool domain = true, bool parentKey = true)
    {
        var zone = new FakeDnsZone();
        var sendGrid = new FakeSendGridProvisioning { Zone = zone };
        var fake = new FakeSendGrid { Provisioning = sendGrid };
        var dmarc = new FakeDmarcChecker();
        var app = _api.WithWebHostBuilder(b =>
        {
            if (ips)
                b.UseSetting(MessagingProviders.SendGridIpsKey + ":0", Ip);
            if (domain)
                b.UseSetting(MessagingProviders.EmailSharedParentDomainKey, Parent);
            if (!parentKey)
                b.UseSetting(MessagingProviders.SendGridParentApiKeyKey, "");
            // The real SendGrid adapter sends (the test environment otherwise forces the logging providers).
            b.UseSetting(MessagingProviderOptions.ForceLoggingKey, "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IHttpClientFactory>(fake.Factory);
                s.AddSingleton<IDmarcChecker>(dmarc);
                if (dns)
                    s.AddSingleton<IDnsZoneClient>(zone);
            });
        });
        _hosts.Add(app);
        var op = await OperatorSignIn.CreateAsync(app.Services, () => app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), _api.Time);
        return new Host(app, fake, sendGrid, zone, dmarc, op);
    }

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync() => await CrmTestData.TenantAsync(Sql, "Sgp");

    private async Task<JsonElement> SendAsync(Host h, HttpMethod method, string path, object? body, HttpStatusCode expected, string? problemType = null,
        Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        var response = await h.Op.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {text}");
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}"
            + (response.StatusCode == HttpStatusCode.InternalServerError ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)])) : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return json;
    }

    private Task<JsonElement> ActAsync(Host h, Guid tenantId, string action, object body, HttpStatusCode expected = HttpStatusCode.OK, string? problemType = null) =>
        SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/{action}", body, expected, problemType);

    private async Task<MessagingOnboarding?> StepAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
    }

    private async Task<List<ProviderConnection>> ConnectionsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().OrderBy(c => c.CreatedAt).ToListAsync();
    }

    private async Task<string?> SenderAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderSender>().AsNoTracking()
            .Where(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Email && s.Status == ProviderSenderStatus.Active)
            .OrderByDescending(s => s.IsDefault).Select(s => s.Address).FirstOrDefaultAsync();
    }

    private async Task<(string? Tenant, string? Rooftop)> SlugsAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return (await EmailSlugs.StoredAsync(db, null, default), await EmailSlugs.StoredAsync(db, rooftopId, default));
    }

    private async Task<List<object?[]>> AdminQueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private static SendGridConnectionConfig Config(ProviderConnection connection) => SendGridProvisioning.Config(connection)!;

    /// <summary>Runs the reconciler for the tenant as the scheduler would: in one transaction on a dp_app context.</summary>
    private async Task ReconcileAsync(Host h, Guid tenantId)
    {
        var sp = h.Services;
        var handler = new OnboardingReconcilerJobHandler(sp.GetRequiredService<TwilioProvisioningClient>(), sp.GetRequiredService<ConnectionSecretReader>(),
            sp.GetRequiredService<OnboardingService>(), sp.GetRequiredService<ProviderConnectionService>(), _api.Time,
            sp.GetRequiredService<ILogger<OnboardingReconcilerJobHandler>>(), OnboardingReconcilerJobHandler.DefaultBatchSize,
            sp.GetRequiredService<SendGridProvisioningClient>(), ApiFactory.SendGridParentApiKey, sp.GetRequiredService<ProviderWebhookRouteService>());
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.OnboardingReconcileJob, tenantId, 1, Guid.NewGuid()), db, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<DateTime?> ReconcileDueAsync(Guid tenantId) => (DateTime?)(await AdminQueryAsync(tenantId,
        "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @t AND CompletedAt IS NULL",
        ("@t", tenantId), ("@k", CrmEvents.OnboardingReconcileJob))).Select(r => r[0]).FirstOrDefault();

    /// <summary>Subuser and subdomain, the domain validated at once (the fake zone is what SendGrid checks).</summary>
    private async Task<(ProviderConnection Connection, string TenantSlug)> GroupLiveOnSubdomainAsync(Host h, Guid tenantId)
    {
        await ActAsync(h, tenantId, "subuser", new { });
        var subdomain = await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal("Done", subdomain.GetProperty("status").GetString());
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        await using var db = TenantScope.Create(Sql, tenantId);
        return (connection, (await EmailSlugs.StoredAsync(db, null, default))!);
    }

    /// <summary>POSTs a signed event batch to the route key's URL, signed with <paramref name="key"/> now.</summary>
    private async Task<HttpStatusCode> PostEventsAsync(Host h, string routeKey, ECDsa key)
    {
        var body = Encoding.UTF8.GetBytes("""[{"event":"processed","email":"nobody@example.com","timestamp":1700000000}]""");
        var timestamp = FakeSendGrid.Timestamp(_api.Time.GetUtcNow());
        var request = new HttpRequestMessage(HttpMethod.Post, SendGridEmailProvider.EventsPath(routeKey)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.TryAddWithoutValidation(SendGridSignature.SignatureHeader, FakeSendGrid.Sign(key, timestamp, body));
        request.Headers.TryAddWithoutValidation(SendGridSignature.TimestampHeader, timestamp);
        var client = h.App.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        return (await client.SendAsync(request)).StatusCode;
    }

    private string Everything(IEnumerable<object?[]> audit) =>
        string.Join("\n", _seen) + string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)) + string.Join("\n", audit.Select(r => string.Join("|", r)));

    private static void AssertNoProviderText(string text)
    {
        foreach (var value in new[] { "(fake error text)", "(fake reason text)", ApiFactory.SendGridParentApiKey })
            Assert.DoesNotContain(value, text, StringComparison.Ordinal);
    }

    // ---- the brief's tests -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Subuser_creates_connection_with_scoped_key()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var created = await ActAsync(h, tenantId, "subuser", new { });
        var connectionId = created.GetProperty("connectionId").GetGuid();
        var username = SendGridProvisioning.SubuserName(tenantId);

        var subuser = Assert.Single(h.SendGrid.Subusers.Values);
        Assert.Equal(username, subuser.Username);
        Assert.Equal<string>([Ip], subuser.Ips);
        Assert.Equal(username + "@" + Parent, subuser.Email);
        // Ruling 5: exactly mail.send (the suppression sync uses the parent key on-behalf-of the subuser, never this key).
        var key = Assert.Single(h.SendGrid.ApiKeys.Values);
        Assert.Equal((username, SendGridProvisioning.KeyName(tenantId)), (key.Subuser, key.Name));
        Assert.Equal<string>(["mail.send"], key.Scopes);
        // Every call used the parent key; the key's own calls went on-behalf-of the subuser.
        Assert.All(h.Fake.Requests, r => Assert.Equal("Bearer " + ApiFactory.SendGridParentApiKey, r.Authorization));
        Assert.All(h.Fake.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/v3/api_keys", StringComparison.Ordinal)), r => Assert.Equal(username, r.OnBehalfOf));

        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        Assert.Equal(connectionId, connection.Id);
        Assert.Equal((ProviderKind.SendGrid, ProviderChannel.Email, ProviderConnectionStatus.Active, (Guid?)null),
            (connection.Provider, connection.Channel, connection.Status, connection.RooftopId));
        Assert.Equal((username, SendGridRegion.Global), (Config(connection).Subuser, Config(connection).Region));
        Assert.Equal((1, key.Secret[^4..]), (connection.SecretVersion, connection.SecretHint));
        var read = await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(tenantId, connectionId, 1, default);
        Assert.Equal(key.Secret, read.SendGridApiKey);
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))!;
        Assert.Equal((OnboardingStepStatus.Done, username), (step.Status, step.ProviderRef));

        // Idempotent: a second call reuses everything and creates nothing at SendGrid.
        var posts = h.Fake.Requests.Count(r => r.Method != HttpMethod.Get);
        Assert.Equal(connectionId, (await ActAsync(h, tenantId, "subuser", new { })).GetProperty("connectionId").GetGuid());
        Assert.Equal(posts, h.Fake.Requests.Count(r => r.Method != HttpMethod.Get));
        Assert.Single(await ConnectionsAsync(tenantId));

        // The key appears in no response, log or audit row (the request bodies to SendGrid are the fake's own record); the Ops row names the operator.
        var audit = await AdminQueryAsync(tenantId, "SELECT Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N'') FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId));
        var everything = Everything(audit);
        Assert.DoesNotContain(key.Secret, everything, StringComparison.Ordinal);
        AssertNoProviderText(everything);
        var ops = Assert.Single(audit, r => (string)r[0]! == "Ops:ProvisionEmail");
        Assert.Equal(h.Op.AccountId.ToString(), JsonDocument.Parse((string)ops[2]!).RootElement.GetProperty("Operator").GetString(), ignoreCase: true);
    }

    [Fact]
    public async Task Subdomain_writes_cnames_and_configures_signed_webhook()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        var h = await HostAsync();
        // Not before the subuser.
        var early = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal(OnboardingSteps.Subuser, early.GetProperty("blockingStep").GetString());
        var (connection, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var username = SendGridProvisioning.SubuserName(tenantId);

        // The tenant's slug names its subdomain, authenticated for its subuser.
        Assert.True(EmailSlugs.IsValid(tenantSlug));
        Assert.StartsWith("sgp-", tenantSlug, StringComparison.Ordinal);
        var domain = Assert.Single(h.SendGrid.Domains.Values);
        Assert.Equal((tenantSlug + "." + Parent, username), (domain.Name, domain.Subuser));
        // Its CNAMEs are in the zone, under the tenant's own names only.
        Assert.Equal(3, h.Dns.Cnames.Count);
        foreach (var record in domain.Records)
            Assert.Equal(record.Data, h.Dns.Lookup(record.Host));
        Assert.All(h.Dns.Cnames.Keys, name => Assert.EndsWith("." + tenantSlug, name, StringComparison.Ordinal));
        Assert.Contains("s1._domainkey." + tenantSlug, h.Dns.Cnames.Keys);
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, domain.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), (step.Status, step.ProviderRef));

        // The signed event webhook: signing on, its public key in ConfigJson (not a secret), the URL on the connection's active route key.
        var hook = h.SendGrid.Webhooks[username];
        Assert.True(hook.Signed && hook.Enabled);
        Assert.All(new[] { "delivered", "bounce", "deferred", "dropped", "spam_report", "unsubscribe", "group_unsubscribe" }, e => Assert.True(hook.Events[e]));
        var config = Config(Assert.Single(await ConnectionsAsync(tenantId)));
        Assert.Equal(hook.PublicKey, config.EventWebhookPublicKey);
        Assert.Null(config.PreviousEventWebhookPublicKey);
        var routeKey = (await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(routeKey), hook.Url);
        // Events SendGrid signs with that key are accepted there.
        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, routeKey, hook.Key!));

        // Each rooftop sends from {rooftopSlug}@{tenantSlug}.{parent}.
        foreach (var rooftop in new[] { rooftopA, rooftopB })
        {
            var (_, rooftopSlug) = await SlugsAsync(tenantId, rooftop);
            Assert.Equal($"{rooftopSlug}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, rooftop));
        }

        // A re-run is idempotent at SendGrid (no second domain) and in the zone (the same records).
        await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Single(h.SendGrid.Domains.Values);
        Assert.Equal(3, h.Dns.Cnames.Count);
        AssertNoProviderText(Everything([]));
    }

    [Fact]
    public async Task From_address_uses_tenant_subdomain_until_own_domain_live()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        var (_, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);
        var onSubdomain = $"{slugA}@{tenantSlug}.{Parent}";
        Assert.Equal(onSubdomain, await SenderAsync(tenantId, rooftopA));

        // Requested: the CNAMEs come back for the dealer; nothing is written to our zone; the From address does not move.
        var writes = h.Dns.Writes.Count;
        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "FakeMotors-A.example." });
        var records = requested.GetProperty("dnsRecords").EnumerateArray().ToList();
        Assert.Equal(3, records.Count);
        Assert.All(records, r =>
        {
            Assert.Equal("cname", r.GetProperty("type").GetString());
            Assert.EndsWith(".fakemotors-a.example", r.GetProperty("host").GetString(), StringComparison.Ordinal);
        });
        Assert.Equal(writes, h.Dns.Writes.Count);
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainRequested))!;
        Assert.Equal((OnboardingStepStatus.Done, "fakemotors-a.example"), (step.Status, step.ProviderRef));
        Assert.Equal(onSubdomain, await SenderAsync(tenantId, rooftopA));

        // Not published by the dealer yet: not verified, the From address stays on the subdomain.
        var notYet = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DomainNotVerified, notYet.GetProperty("reasonCode").GetString());
        Assert.Equal(OnboardingStepStatus.ActionRequired, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.Status);
        Assert.Null(await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.Live));
        Assert.Equal(onSubdomain, await SenderAsync(tenantId, rooftopA));

        // A re-run of the subdomain while the own domain is not live keeps the subdomain address.
        await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal(onSubdomain, await SenderAsync(tenantId, rooftopA));
        AssertNoProviderText(Everything([]));
    }

    [Fact]
    public async Task Own_domain_records_can_be_read_without_writing_and_another_domain_replaces_an_unverified_one()
    {
        // Staff console Task 15: GET own-domain reads the unit's domain and its records (with SendGrid's per-record state) again; it takes no
        // lock, writes no step and no audit row, and creates nothing. Before verification another domain re-points the unit.
        var (tenantId, rooftopA, _) = await TenantAsync();
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            await db.SaveChangesAsync();
        }
        var h = await HostAsync();
        await GroupLiveOnSubdomainAsync(h, tenantId);
        var read = $"/ops/tenants/{tenantId}/onboarding/email/own-domain?rooftopId={rooftopA}";

        // Nothing requested yet: out of order at domain-requested; an unknown store: 404.
        var none = await SendAsync(h, HttpMethod.Get, read, null, HttpStatusCode.Conflict, "https://dealer-platform/errors/onboarding-out-of-order");
        Assert.Equal(OnboardingSteps.DomainRequested, none.GetProperty("blockingStep").GetString());
        await SendAsync(h, HttpMethod.Get, $"/ops/tenants/{tenantId}/onboarding/email/own-domain?rooftopId={Guid.NewGuid()}", null, HttpStatusCode.NotFound);

        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-read.example" });
        var records = requested.GetProperty("dnsRecords").EnumerateArray().ToList();
        Assert.All(records, r => Assert.False(r.GetProperty("valid").GetBoolean()));
        // The dealer publishes one record: the read says which one SendGrid found.
        var first = records[0];
        h.SendGrid.ExternalDns[first.GetProperty("host").GetString()!] = first.GetProperty("data").GetString()!;
        var stepBefore = (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainRequested))!;
        var auditBefore = (await AdminQueryAsync(tenantId, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))[0][0];
        while (h.Fake.Requests.TryDequeue(out _))
        {
        }

        var again = await SendAsync(h, HttpMethod.Get, read, null, HttpStatusCode.OK);
        Assert.Equal(("fakemotors-read.example", rooftopA), (again.GetProperty("domain").GetString(), again.GetProperty("rooftopId").GetGuid()));
        var states = again.GetProperty("dnsRecords").EnumerateArray().ToDictionary(r => r.GetProperty("host").GetString()!, r => r.GetProperty("valid").GetBoolean());
        Assert.Equal(records.Count, states.Count);
        Assert.True(states[first.GetProperty("host").GetString()!]);
        Assert.Equal(records.Count - 1, states.Values.Count(v => !v));
        Assert.All(h.Fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        var stepAfter = (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainRequested))!;
        Assert.Equal(stepBefore.RowVersion, stepAfter.RowVersion);
        Assert.Equal(auditBefore, (await AdminQueryAsync(tenantId, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))[0][0]);
        // The domain and the record values are not logged.
        Assert.DoesNotContain("fakemotors-read.example", string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)), StringComparison.Ordinal);

        // A failed check, then another domain before verification: the unit now names the new domain, its own records come back, the check's
        // result stays on domain-verified until the next check, and the first domain's authentication is left in SendGrid (not deleted).
        await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        var swapped = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-other.example" });
        Assert.All(swapped.GetProperty("dnsRecords").EnumerateArray(), r => Assert.EndsWith("fakemotors-other.example", r.GetProperty("host").GetString()!, StringComparison.Ordinal));
        Assert.Equal("fakemotors-other.example", (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainRequested))!.ProviderRef);
        Assert.Equal((OnboardingStepStatus.ActionRequired, SendGridProvisioning.DomainNotVerified),
            ((await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.Status,
             (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.LastError));
        Assert.Contains(h.SendGrid.Domains.Values, d => d.Name == "fakemotors-read.example");
        Assert.Equal("fakemotors-other.example", (await SendAsync(h, HttpMethod.Get, read, null, HttpStatusCode.OK)).GetProperty("domain").GetString());
    }

    [Fact]
    public async Task Own_domain_verify_switches_from_address()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email); // email.included (and EmailGroup rows, removed below)
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new TenantSetting { TenantId = tenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = "America/New_York" });
            await db.SaveChangesAsync();
        }
        var h = await HostAsync();
        var (_, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);
        var (_, slugB) = await SlugsAsync(tenantId, rooftopB);

        // Rooftop A's own domain, published by the dealer, verified: A moves, B stays on the subdomain.
        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-a.example" });
        foreach (var r in requested.GetProperty("dnsRecords").EnumerateArray())
            h.SendGrid.ExternalDns[r.GetProperty("host").GetString()!] = r.GetProperty("data").GetString()!;
        // Fix round 1 (M1): SPF/DKIM valid but no DMARC policy yet: 409 dmarc-missing, nothing switches.
        h.Dmarc.Txt["fakemotors-a.example"] = ["v=spf1 include:sendgrid.example ~all", "v=DMARC1; rua=mailto:x@reports.example"];
        var noDmarc = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DmarcMissing, noDmarc.GetProperty("reasonCode").GetString());
        Assert.Equal((OnboardingStepStatus.ActionRequired, SendGridProvisioning.DmarcMissing),
            ((await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.Status,
             (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.LastError));
        Assert.Null(await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.Live));
        Assert.Equal($"{slugA}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, rooftopA));
        h.Dmarc.Publish("fakemotors-a.example");
        var verified = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA });
        Assert.Equal((OnboardingSteps.Live, "Done"), (verified.GetProperty("step").GetString(), verified.GetProperty("status").GetString()));
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.Status);
        Assert.Equal($"{slugA}@fakemotors-a.example", await SenderAsync(tenantId, rooftopA));
        Assert.Equal($"{slugB}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, rooftopB));
        // Both own domains were authenticated in the group's subuser; none was written to our zone.
        Assert.All(h.SendGrid.Domains.Values, d => Assert.Equal(SendGridProvisioning.SubuserName(tenantId), d.Subuser));
        Assert.Equal(3, h.Dns.Cnames.Count);

        // The group's own domain: B (no live domain of its own) moves; A keeps its rooftop domain. A re-run of the subdomain keeps both.
        var group = await ActAsync(h, tenantId, "own-domain", new { domain = "fakegroup.example" });
        foreach (var r in group.GetProperty("dnsRecords").EnumerateArray())
            h.SendGrid.ExternalDns[r.GetProperty("host").GetString()!] = r.GetProperty("data").GetString()!;
        h.Dmarc.Publish("fakegroup.example", "v=DMARC1; p=none");
        await ActAsync(h, tenantId, "own-domain/verify", new { });
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailGroupDomain, null, OnboardingSteps.Live))!.Status);
        Assert.Equal($"{slugB}@fakegroup.example", await SenderAsync(tenantId, rooftopB));
        Assert.Equal($"{slugA}@fakemotors-a.example", await SenderAsync(tenantId, rooftopA));
        await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal($"{slugB}@fakegroup.example", await SenderAsync(tenantId, rooftopB));
        Assert.Equal($"{slugA}@fakemotors-a.example", await SenderAsync(tenantId, rooftopA));
        // Fix round 1 (M5): asking for the verified domain again returns its records without touching a step or creating anything.
        var posts = h.Fake.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/whitelabel/domains");
        var again = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-a.example" });
        Assert.Equal(3, again.GetProperty("dnsRecords").GetArrayLength());
        Assert.Equal((OnboardingSteps.Live, "Done"), (again.GetProperty("step").GetString(), again.GetProperty("status").GetString()));
        Assert.Equal(posts, h.Fake.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/whitelabel/domains"));
        foreach (var stepName in OnboardingSteps.For(OnboardingTrack.EmailRooftopDomain))
            Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, stepName))!.Status);
        Assert.Equal($"{slugA}@fakemotors-a.example", await SenderAsync(tenantId, rooftopA));
        // Once verified, the unit's domain cannot be swapped by accident.
        var swap = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "other-a.example" }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("own-domain-already-verified", swap.GetProperty("reasonCode").GetString());

        // Carried requirement 2: a real send goes From the own domain, while Reply-To stays the rooftop's crm inbound address (the routing truth).
        var replyTo = $"crm-{Guid.NewGuid():N}@inbound.dealer.example";
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopA, "Email", replyTo, "crm");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            // The rooftop's own-domain track is Done and the subuser is Done: email is live for A.
            Assert.True(await h.Services.GetRequiredService<IChannelLiveStatus>().IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Email, default));
        }
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Test", "Recipient", emails: [to]);
        Guid messageId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var queued = await h.Services.GetRequiredService<MessageService>().QueueAsync(db,
                new SendMessageInput(customerId, rooftopA, ContactChannel.Email, to, null, "<p>Your vehicle is ready.</p>", "Vehicle ready"),
                MessagePurpose.Transactional, new HashSet<Guid> { rooftopA }, default);
            messageId = queued.MessageId!.Value;
        }
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        var mail = JsonDocument.Parse(Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath).Body).RootElement;
        Assert.Equal($"{slugA}@fakemotors-a.example", mail.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal(replyTo, mail.GetProperty("reply_to").GetProperty("email").GetString());
        AssertNoProviderText(Everything([]));
    }

    [Fact]
    public async Task Slug_is_stable_and_safe()
    {
        // Pure derivation: transliterated, lower case, hyphenated, trimmed, capped.
        Assert.Equal("cafe-unicode-motors-and-sons", EmailSlugs.Derive("  Café Ünïcode Motors & Sons!! ", "dealer"));
        Assert.Equal("aeoa-bil-strasse", EmailSlugs.Derive("ÆØÅ Bil — Straße", "dealer"));
        Assert.Equal("dealer", EmailSlugs.Derive("¡¿!!", "dealer"));
        Assert.Equal("store", EmailSlugs.Derive(null, "store"));
        var longName = EmailSlugs.Derive(new string('a', 39) + " b c d", "dealer");
        Assert.Equal(new string('a', 39), longName);
        Assert.True(longName.Length <= EmailSlugs.MaxLength);
        foreach (var name in new[] { "Ünïcode", "---a---", "日本語 Motors", "a.b.c", "O'Brien's Ford", "x" + new string('-', 60) + "y" })
            Assert.True(EmailSlugs.IsValid(EmailSlugs.Derive(name, "dealer")), name);
        // Reserved names get a suffix; ordinary names that merely start like one do not.
        foreach (var reserved in new[] { "www", "mail", "api", "admin", "em123", "s1", "s2", "url7", "postmaster" })
        {
            Assert.True(EmailSlugs.IsReserved(reserved), reserved);
            Assert.Equal(reserved + "-2", EmailSlugs.Candidates(reserved).First());
        }
        Assert.False(EmailSlugs.IsReserved("emerson-motors"));
        // Fix round 1 (M6): purely numeric labels are reserved too; a name with digits and letters is not.
        Assert.True(EmailSlugs.IsReserved("2024"));
        Assert.Equal("2024-2", EmailSlugs.Candidates(EmailSlugs.Derive("2024!", "dealer")).First());
        Assert.False(EmailSlugs.IsReserved("2024-motors"));
        Assert.Equal("emerson-motors", EmailSlugs.Candidates("emerson-motors").First());
        Assert.Equal(EmailSlugs.MaxLength, EmailSlugs.Candidate(new string('z', 40), 12).Length);
        Assert.EndsWith("-12", EmailSlugs.Candidate(new string('z', 40), 12), StringComparison.Ordinal);

        // Platform-wide tenant uniqueness: two tenants whose names derive alike get distinct slugs (the second a numeric suffix), although RLS
        // hides each from the other.
        var shared = "Slugco " + Guid.NewGuid().ToString("N")[..8];
        var (t1, r1) = await TestData.SeedTenantAsync(Sql, shared);
        var (t2, _) = await TestData.SeedTenantAsync(Sql, shared.ToUpperInvariant() + "!");
        string s1, s2;
        await using (var db = TenantScope.Create(Sql, t1))
            s1 = await EmailSlugs.EnsureTenantSlugAsync(db, t1, default);
        await using (var db = TenantScope.Create(Sql, t2))
            s2 = await EmailSlugs.EnsureTenantSlugAsync(db, t2, default);
        Assert.Equal(EmailSlugs.Derive(shared, "dealer"), s1);
        Assert.Equal(s1 + "-2", s2);

        // Rooftop slugs are unique within the tenant.
        var r2 = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, t1))
        {
            db.Add(new Rooftop { Id = r2, TenantId = t1, Name = shared + " Main", DealerCode = "D-" + r2.ToString("N")[..8] });
            await db.SaveChangesAsync();
        }
        string a, b;
        await using (var db = TenantScope.Create(Sql, t1))
        {
            a = await EmailSlugs.EnsureRooftopSlugAsync(db, t1, r1, default);
            b = await EmailSlugs.EnsureRooftopSlugAsync(db, t1, r2, default);
        }
        Assert.Equal(a + "-2", b);

        // Stable: renaming the tenant or rooftop never moves a stored slug.
        await using (var admin = TenantScope.Create(Sql, t1, connectionString: Sql.AdminConnectionString))
        {
            var tenant = await admin.Set<Tenant>().SingleAsync(t => t.Id == t1);
            tenant.Name = "Renamed " + Guid.NewGuid().ToString("N")[..8];
            await admin.SaveChangesAsync();
        }
        await using (var db = TenantScope.Create(Sql, t1))
        {
            (await db.Set<Rooftop>().SingleAsync(r => r.Id == r1)).Name = "Renamed Rooftop";
            await db.SaveChangesAsync();
            Assert.Equal(s1, await EmailSlugs.EnsureTenantSlugAsync(db, t1, default));
            Assert.Equal(a, await EmailSlugs.EnsureRooftopSlugAsync(db, t1, r1, default));
        }
        // And the app cannot change one (manifest ReadInsert), nor can any writer store a malformed one (CHECK).
        await using (var app = await Db.OpenAsync(Sql.AppConnectionString, t1))
        {
            var denied = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(app, "UPDATE integration.MessagingSlug SET Slug = N'moved' WHERE TenantId = @t", ("@t", t1)));
            Assert.Equal(229, denied.Number);
        }
        await using (var db = TenantScope.Create(Sql, t2))
        {
            db.Add(new MessagingSlug { TenantId = t2, RooftopId = (await db.Set<Rooftop>().FirstAsync()).Id, Slug = "Bad_Slug" });
            var bad = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Assert.IsType<SqlException>(bad.InnerException).Number);
        }
    }

    // ---- idempotent creates (ruling: a timed-out create then a retry creates exactly one) ------------------------------------------------------

    [Fact]
    public async Task Timed_out_subuser_and_key_creates_then_retry_creates_exactly_one()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        // SendGrid creates the subuser, then the call times out.
        h.SendGrid.FailAfterApply = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath == "/v3/subusers" ? new TaskCanceledException("simulated timeout") : null;
        var unknown = await ActAsync(h, tenantId, "subuser", new { }, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.OutcomeUnknown, unknown.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser))!;
        Assert.Equal((OnboardingStepStatus.InProgress, SendGridProvisioning.OutcomeUnknown, SendGridProvisioning.SubuserName(tenantId)),
            (step.Status, step.LastError, step.ProviderRef));
        Assert.Single(h.SendGrid.Subusers.Values);
        Assert.Empty(await ConnectionsAsync(tenantId));

        // The retry finds it by name: exactly one subuser, one create, ever.
        h.SendGrid.FailAfterApply = null;
        await ActAsync(h, tenantId, "subuser", new { });
        Assert.Single(h.SendGrid.Subusers.Values);
        Assert.Single(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/subusers");

        // The key: SendGrid creates it, the reply is lost (its secret never reaches us). The retry deletes that key and creates one: exactly one.
        var (t2, _, _) = await TenantAsync();
        var user2 = SendGridProvisioning.SubuserName(t2);
        h.SendGrid.FailAfterApply = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath == "/v3/api_keys" && seen.OnBehalfOf == user2
            ? new HttpRequestException("reset", new IOException()) : null;
        await ActAsync(h, t2, "subuser", new { }, HttpStatusCode.BadGateway, ProvisioningFailed);
        var lost = Assert.Single(h.SendGrid.KeysOf(user2));
        Assert.Empty(await ConnectionsAsync(t2));
        h.SendGrid.FailAfterApply = null;
        await ActAsync(h, t2, "subuser", new { });
        var key = Assert.Single(h.SendGrid.KeysOf(user2));
        Assert.NotEqual(lost.Id, key.Id);
        var connection = Assert.Single(await ConnectionsAsync(t2));
        Assert.Equal(key.Secret, (await h.Services.GetRequiredService<ConnectionSecretReader>().GetAsync(t2, connection.Id, connection.SecretVersion, default)).SendGridApiKey);
        Assert.Single(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/subusers" && r.Body.Contains(user2, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timed_out_domain_authentication_then_retry_creates_exactly_one()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        h.SendGrid.FailAfterApply = seen => seen.Method == HttpMethod.Post && seen.Uri.AbsolutePath == "/v3/whitelabel/domains" ? new TaskCanceledException("simulated timeout") : null;
        var unknown = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.BadGateway, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.OutcomeUnknown, unknown.GetProperty("reasonCode").GetString());
        Assert.Equal((OnboardingStepStatus.InProgress, SendGridProvisioning.OutcomeUnknown),
            ((await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.Status,
             (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError));
        Assert.Single(h.SendGrid.Domains.Values);
        Assert.Empty(h.Dns.Writes);

        h.SendGrid.FailAfterApply = null;
        var done = await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal("Done", done.GetProperty("status").GetString());
        Assert.Single(h.SendGrid.Domains.Values);
        Assert.Single(h.Fake.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v3/whitelabel/domains");
        Assert.Equal(3, h.Dns.Cnames.Count);
    }

    // ---- carried requirement 1: event webhook key rotation; failed re-runs ------------------------------------------------------------------

    [Fact]
    public async Task Webhook_key_rotation_keeps_previous_key_for_24_hours()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var (connection, _) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var username = SendGridProvisioning.SubuserName(tenantId);
        var hook = h.SendGrid.Webhooks[username];
        var (oldKey, oldPublic) = (hook.Key!, hook.PublicKey!);

        // SendGrid now signs with a new key; the re-run stores it and keeps the old one as previous, retired now.
        h.SendGrid.RotateEventKey(username);
        var (newKey, newPublic) = (hook.Key!, hook.PublicKey!);
        await ActAsync(h, tenantId, "subdomain", new { });
        var config = Config(Assert.Single(await ConnectionsAsync(tenantId)));
        Assert.Equal((newPublic, oldPublic), (config.EventWebhookPublicKey, config.PreviousEventWebhookPublicKey));
        Assert.Equal(_api.Time.GetUtcNow().UtcDateTime, config.PreviousKeyRetiredAt!.Value, TimeSpan.FromSeconds(2));

        // The same key again: nothing rotates (the previous key is not overwritten with the current one).
        await ActAsync(h, tenantId, "subdomain", new { });
        var again = Config(Assert.Single(await ConnectionsAsync(tenantId)));
        Assert.Equal((newPublic, oldPublic), (again.EventWebhookPublicKey, again.PreviousEventWebhookPublicKey));
        Assert.Equal(config.PreviousKeyRetiredAt, again.PreviousKeyRetiredAt);

        // Events signed with either key verify now (in flight); after 24 h only the new one does.
        var routeKey = (await h.Services.GetRequiredService<ProviderWebhookRouteService>().GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.Equal(ApiFactory.WebhooksPublicBaseUrl + SendGridEmailProvider.EventsPath(routeKey), hook.Url);
        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, routeKey, oldKey));
        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, routeKey, newKey));
        _api.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(HttpStatusCode.NotFound, await PostEventsAsync(h, routeKey, oldKey));
        Assert.Equal(HttpStatusCode.OK, await PostEventsAsync(h, routeKey, newKey));
    }

    [Fact]
    public async Task Failed_webhook_rerun_keeps_old_key_and_step_done()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var (connection, _) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var hook = h.SendGrid.Webhooks[SendGridProvisioning.SubuserName(tenantId)];
        var key0 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;

        // SendGrid refuses the URL update: the live key stays active, SendGrid keeps its URL, the step stays Done with the reason.
        h.SendGrid.Intercept = seen => seen.Method == HttpMethod.Patch && seen.Uri.AbsolutePath == SendGridProvisioning.EventSettingsPath
            ? FakeSendGridProvisioning.Error(HttpStatusCode.BadRequest) : null;
        var failed = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.WebhookUpdateFailed, failed.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, SendGridProvisioning.WebhookUpdateFailed), (step.Status, step.LastError));
        Assert.Equal(key0, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
        Assert.Contains(key0, hook.Url, StringComparison.Ordinal);
        h.SendGrid.Intercept = null;

        // SendGrid applies it but the reply is lost: a read confirms the new URL, so the new key is promoted and the error cleared.
        h.SendGrid.FailAfterApply = seen => seen.Method == HttpMethod.Patch && seen.Uri.AbsolutePath == SendGridProvisioning.EventSettingsPath
            ? new TaskCanceledException("simulated timeout") : null;
        await ActAsync(h, tenantId, "subdomain", new { });
        h.SendGrid.FailAfterApply = null;
        var key1 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.NotEqual(key0, key1);
        Assert.Contains(key1, hook.Url, StringComparison.Ordinal);
        Assert.Null((await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError);

        // A staged key that aged past the grace before promotion (SQL 50044): recorded, not a 500; the step stays Done, the previous key active.
        h.Services.GetRequiredService<SendGridProvisioning>().BeforePromote = async routeId =>
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
            await Db.ExecAsync(admin, "UPDATE integration.ProviderWebhookRoute SET RetiredAt = DATEADD(day, -8, SYSUTCDATETIME()) WHERE Id = @id", ("@id", routeId));
        };
        try
        {
            var expired = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            Assert.Equal(SendGridProvisioning.WebhookUpdateFailed, expired.GetProperty("reasonCode").GetString());
        }
        finally
        {
            h.Services.GetRequiredService<SendGridProvisioning>().BeforePromote = null;
        }
        Assert.Equal(key1, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.Status);
        AssertNoProviderText(Everything([]));
    }

    // ---- ruling 2: only the tenant's own names in the zone -----------------------------------------------------------------------------------

    [Fact]
    public async Task Dns_records_outside_the_tenant_subdomain_are_refused()
    {
        // Pure: the tenant's own names relative to the zone, nothing else.
        Assert.Equal("em1.acme", SendGridProvisioning.ScopedRelativeName("EM1.Acme.send.dealer.example.", "acme", Parent, Parent));
        Assert.Equal("s1._domainkey.acme", SendGridProvisioning.ScopedRelativeName("s1._domainkey.acme.send.dealer.example", "acme", Parent, Parent));
        Assert.Equal("acme", SendGridProvisioning.ScopedRelativeName("acme.send.dealer.example", "acme", Parent, Parent));
        Assert.Equal("em1.acme.send", SendGridProvisioning.ScopedRelativeName("em1.acme.send.dealer.example", "acme", Parent, "dealer.example"));
        foreach (var host in new[]
                 {
                     "em1.other.send.dealer.example", "em1.acme2.send.dealer.example", "em1.xacme.send.dealer.example", "send.dealer.example",
                     "em1.send.dealer.example", "dealer.example", "em1.acme.send.dealer.example.evil.example", "em1.acme.evil.example", "em 1.acme.send.dealer.example",
                 })
            Assert.Null(SendGridProvisioning.ScopedRelativeName(host, "acme", Parent, Parent));
        Assert.Null(SendGridProvisioning.ScopedRelativeName("em1.acme.send.dealer.example", "acme", Parent, "other.example"));

        // Through the action: one record outside the tenant's subdomain refuses them all; nothing is written.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        h.SendGrid.RecordsFor = (domain, id) =>
        [
            ("mail_cname", $"em{id}.{domain}", "cname", $"u{id}.wl.sendgrid.example"),
            ("dkim1", $"s1._domainkey.other-dealer.{Parent}", "cname", $"s1.domainkey.u{id}.wl.sendgrid.example"),
        ];
        var refused = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DnsRecordOutOfScope, refused.GetProperty("reasonCode").GetString());
        Assert.Equal((OnboardingStepStatus.ActionRequired, SendGridProvisioning.DnsRecordOutOfScope),
            ((await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.Status,
             (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError));
        Assert.Empty(h.Dns.Writes);
        // The apex too.
        var domain = Assert.Single(h.SendGrid.Domains.Values);
        domain.Records.Clear();
        domain.Records.Add(("mail_cname", Parent, "cname", "u1.wl.sendgrid.example"));
        await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Empty(h.Dns.Writes);
    }

    // ---- settings, impersonation, own-domain refusals ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Provisioning_requires_platform_settings()
    {
        var (tenantId, _, _) = await TenantAsync();
        foreach (var (host, code) in new[]
                 {
                     (await HostAsync(parentKey: false), SendGridProvisioning.ParentNotConfigured),
                     (await HostAsync(ips: false), SendGridProvisioning.IpsNotConfigured),
                     (await HostAsync(domain: false), SendGridProvisioning.DomainNotConfigured),
                 })
        {
            var problem = await ActAsync(host, tenantId, "subuser", new { }, HttpStatusCode.ServiceUnavailable, "https://dealer-platform/errors/" + code);
            Assert.Equal(code, problem.GetProperty("reasonCode").GetString());
            Assert.Empty(host.Fake.Requests);
        }

        // Without AzureDns:* no zone client is registered: the subdomain cannot be published.
        var noDns = await HostAsync(dns: false);
        Assert.Null(noDns.Services.GetService<IDnsZoneClient>());
        await ActAsync(noDns, tenantId, "subuser", new { });
        var requests = noDns.Fake.Requests.Count;
        var dns = await ActAsync(noDns, tenantId, "subdomain", new { }, HttpStatusCode.ServiceUnavailable, "https://dealer-platform/errors/" + SendGridProvisioning.DnsNotConfigured);
        Assert.Equal(SendGridProvisioning.DnsNotConfigured, dns.GetProperty("reasonCode").GetString());
        Assert.Equal(requests, noDns.Fake.Requests.Count);

        // Operators only, never while impersonating.
        await SendAsync(noDns, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/subuser", new { }, HttpStatusCode.Forbidden, impersonate: tenantId);
        await SendAsync(noDns, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email/own-domain", new { domain = "fakemotors.example" }, HttpStatusCode.Forbidden,
            impersonate: tenantId);
    }

    [Fact]
    public async Task Own_domain_refuses_platform_domains_and_bad_format()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        foreach (var domain in new[] { Parent, "acme." + Parent, "x.y." + Parent.ToUpperInvariant(), "dealer.example" })
        {
            var refused = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain }, HttpStatusCode.BadRequest);
            Assert.Contains(SendGridProvisioning.PlatformDomainRefused, refused.GetRawText(), StringComparison.Ordinal);
        }
        foreach (var domain in new[] { "not a domain", "localhost", "-bad.example", "a..example", "example.123", "", "x@fakemotors.example", "https://fakemotors.example" })
            await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain }, HttpStatusCode.BadRequest);
        Assert.Empty(h.SendGrid.Domains);
        Assert.Empty(h.Dns.Writes);
        // A rooftop outside the tenant: 404.
        var (_, otherRooftop, _) = await TenantAsync();
        await ActAsync(h, tenantId, "own-domain", new { rooftopId = otherRooftop, domain = "fakemotors.example" }, HttpStatusCode.NotFound);
    }

    // ---- ruling 6: the test send through the normal path; the reconciler ----------------------------------------------------------------------

    [Fact]
    public async Task Test_send_goes_through_the_normal_path_with_reply_to_on_the_inbound_address()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email); // email.included (and EmailGroup rows, removed below)
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.RemoveRange(await db.Set<MessagingOnboarding>().ToListAsync());
            db.Add(new TenantSetting { TenantId = tenantId, Key = DealerPlatform.Crm.Time.RooftopClock.SettingKey, Value = "America/New_York" });
            await db.SaveChangesAsync();
        }
        var h = await HostAsync();
        var to = $"pat-{Guid.NewGuid():N}@example.com";
        var early = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal(OnboardingSteps.Subuser, early.GetProperty("blockingStep").GetString());
        var (connection, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);

        // The recipient must be a customer; the rooftop needs its crm inbound address (the Reply-To).
        var noCustomer = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("test-send-no-customer", noCustomer.GetProperty("reasonCode").GetString());
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Test", "Recipient", emails: [to]);
        var noInbound = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal("no-sender-address", noInbound.GetProperty("reasonCode").GetString());
        var replyTo = $"crm-{Guid.NewGuid():N}@inbound.dealer.example";
        await Routing.AssignInboundAddressAsync(Sql, tenantId, rooftopA, "Email", replyTo, "crm");

        var queued = await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to });
        var messageId = queued.GetProperty("messageId").GetGuid();
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.WaitingOnProvider, messageId.ToString("D")), (step.Status, step.ProviderRef));

        // The Workers send it through the normal claim: the subuser key, From the subdomain address, Reply-To the inbound address.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, messageId, default));
        var send = Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath);
        var key = Assert.Single(h.SendGrid.ApiKeys.Values);
        Assert.Equal("Bearer " + key.Secret, send.Authorization);
        var mail = JsonDocument.Parse(send.Body).RootElement;
        Assert.Equal($"{slugA}@{tenantSlug}.{Parent}", mail.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal(replyTo, mail.GetProperty("reply_to").GetProperty("email").GetString());
        Assert.Equal(to, mail.GetProperty("personalizations")[0].GetProperty("to")[0].GetProperty("email").GetString());

        // Any other message is still held back: email is not live (exactly the test message passed the gate).
        Guid other;
        await using (var db = TenantScope.Create(Sql, tenantId))
            other = (await h.Services.GetRequiredService<MessageService>().QueueAsync(db,
                new SendMessageInput(customerId, rooftopA, ContactChannel.Email, to, null, "<p>Another transactional email.</p>", "Another"),
                MessagePurpose.Transactional, new HashSet<Guid> { rooftopA }, default)).MessageId!.Value;
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Failed, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, other, default));
        Assert.Single(h.Fake.Requests, r => r.Uri.AbsolutePath == SendGridClient.MailSendPath);

        // Delivered (the event webhook's job) completes the step at the next reconcile, and the reconciler stops.
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!.Status);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == messageId)).DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!.Status);
        Assert.Null(await ReconcileDueAsync(tenantId));

        // Patch after re-review (N3): a re-run before email is live (test-send Done, live not): back to WaitingOnProvider, so the gate's
        // onboarding exemption lets exactly the new email through; delivered, the reconciler makes it Done again.
        var notLive = (await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to })).GetProperty("messageId").GetGuid();
        step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.WaitingOnProvider, notLive.ToString("D"), (string?)null), (step.Status, step.ProviderRef, step.LastError));
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Equal(SendOutcome.Sent, await h.Services.GetRequiredService<MessageService>().SendQueuedAsync(db, notLive, default));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == notLive)).DeliveryStatus = DeliveryStatus.Delivered;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!.Status);
        Assert.Null(await ReconcileDueAsync(tenantId));

        // Final fix wave (F1): email goes live for the group; a test-send re-run (group-level) never takes it down for the rooftops. The step
        // stays Done; a failed test email is only its LastError.
        await SendAsync(h, HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/email-group/live", new { status = "Done", reason = "Test email delivered" },
            HttpStatusCode.OK);
        async Task<bool> EmailLiveAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            return await h.Services.GetRequiredService<IChannelLiveStatus>().IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Email, default);
        }
        Assert.True(await EmailLiveAsync());
        var rerun = (await ActAsync(h, tenantId, "test-send", new { rooftopId = rooftopA, to })).GetProperty("messageId").GetGuid();
        step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.Done, rerun.ToString("D"), OnboardingReconcilerJobHandler.TestSendPending), (step.Status, step.ProviderRef, step.LastError));
        Assert.True(await EmailLiveAsync());
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            (await db.Set<Message>().SingleAsync(m => m.Id == rerun)).DeliveryStatus = DeliveryStatus.Failed;
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(h, tenantId);
        step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend))!;
        Assert.Equal((OnboardingStepStatus.Done, "test-send-failed"), (step.Status, step.LastError));
        Assert.True(await EmailLiveAsync());
        Assert.Null(await ReconcileDueAsync(tenantId));

        // No address, key or provider text in responses, logs or audit rows.
        var audit = await AdminQueryAsync(tenantId, "SELECT Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N'') FROM platform.AuditLog WHERE TenantId = @t AND Action LIKE N'Ops:%'",
            ("@t", tenantId));
        var everything = string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)) + string.Join("\n", audit.Select(r => string.Join("|", r)));
        foreach (var value in new[] { to, replyTo, key.Secret })
            Assert.DoesNotContain(value, everything, StringComparison.OrdinalIgnoreCase);
        AssertNoProviderText(everything + string.Join("\n", _seen));
        Assert.Contains(connection.Id.ToString(), (await ConnectionsAsync(tenantId)).Select(c => c.Id.ToString()));
    }

    [Fact]
    public async Task Reconciler_validates_waiting_subdomain()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        // DNS not visible to SendGrid yet (propagating): the records are written, the step waits, the reconciler is scheduled.
        var zone = h.SendGrid.Zone;
        h.SendGrid.Zone = null;
        var waiting = await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal("WaitingOnProvider", waiting.GetProperty("status").GetString());
        Assert.Equal(3, h.Dns.Cnames.Count);
        Assert.NotNull(await ReconcileDueAsync(tenantId));
        await ReconcileAsync(h, tenantId);
        Assert.Equal(OnboardingStepStatus.WaitingOnProvider, (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.Status);
        Assert.NotNull(await ReconcileDueAsync(tenantId));

        // Propagated: the next poll validates it, Done, and the reconciler stops.
        h.SendGrid.Zone = zone;
        await ReconcileAsync(h, tenantId);
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, OnboardingReconcilerJobHandler.Actor), (step.Status, step.UpdatedByName));
        Assert.Null(await ReconcileDueAsync(tenantId));
        AssertNoProviderText(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)));
    }

    // ---- fix round 1 ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Own_domain_before_subdomain_cannot_make_email_live()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        // I1: without the subdomain step there is no signed event webhook, so neither own-domain action runs.
        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-a.example" }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal((OnboardingSteps.Subdomain, "subdomain-required"), (requested.GetProperty("blockingStep").GetString(), requested.GetProperty("reasonCode").GetString()));
        var verify = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Equal(OnboardingSteps.Subdomain, verify.GetProperty("blockingStep").GetString());
        await ActAsync(h, tenantId, "own-domain/verify", new { }, HttpStatusCode.Conflict, OutOfOrder);
        Assert.Empty(h.SendGrid.Domains);
        Assert.Empty(h.Dmarc.Lookups);

        // And liveness agrees: a whole own-domain track (rooftop or group) plus the subuser is not Live until the subdomain is Done.
        var onboarding = h.Services.GetRequiredService<OnboardingService>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var track in new[] { OnboardingTrack.EmailRooftopDomain, OnboardingTrack.EmailGroupDomain })
                foreach (var step in OnboardingSteps.For(track))
                    Assert.IsType<OnboardingWriteResult.Ok>(await onboarding.SetAsync(db, tenantId, track, track == OnboardingTrack.EmailRooftopDomain ? rooftopA : null,
                        step, OnboardingStepStatus.Done, null, null, "test", default));
        }
        var live = h.Services.GetRequiredService<IChannelLiveStatus>();
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.False(await live.IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Email, default));
        await ActAsync(h, tenantId, "subdomain", new { });
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.True(await live.IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Email, default));
    }

    [Fact]
    public async Task Dmarc_record_rule()
    {
        Assert.True(DmarcRecord.IsValid("v=DMARC1; p=reject"));
        Assert.True(DmarcRecord.IsValid("V=dmarc1;P=quarantine;rua=mailto:a@reports.example"));
        Assert.True(DmarcRecord.IsValid("v=DMARC1; p=none; pct=100"));
        foreach (var bad in new[] { "", "v=DMARC1", "v=DMARC1; rua=mailto:a@reports.example", "p=reject; v=DMARC1", "v=spf1 -all", "v=DMARC1; p=", "v=DMARC1; p=maybe" })
            Assert.False(DmarcRecord.IsValid(bad), bad);
        Assert.True(DmarcRecord.AnyValid(["v=spf1 -all", "v=DMARC1; p=reject"]));
        Assert.False(DmarcRecord.AnyValid(["v=DMARC1; p=reject", "v=DMARC1; p=none"])); // two policies: none applies (RFC 7489)
        Assert.False(DmarcRecord.AnyValid([]));
        var fake = new FakeDmarcChecker();
        Assert.Equal(DmarcStatus.Missing, await fake.CheckAsync("fakemotors.example", default));
        fake.Publish("fakemotors.example");
        Assert.Equal(DmarcStatus.Present, await fake.CheckAsync("fakemotors.example", default));
    }

    [Fact]
    public async Task Dmarc_lookup_failure_leaves_verify_in_progress()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        var (_, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-a.example" });
        foreach (var r in requested.GetProperty("dnsRecords").EnumerateArray())
            h.SendGrid.ExternalDns[r.GetProperty("host").GetString()!] = r.GetProperty("data").GetString()!;
        h.Dmarc.Unavailable["fakemotors-a.example"] = true;
        var unavailable = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.ServiceUnavailable, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DmarcUnavailable, unavailable.GetProperty("reasonCode").GetString());
        Assert.Equal(OnboardingStepStatus.InProgress, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.Status);
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);
        Assert.Equal($"{slugA}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, rooftopA));
    }

    [Fact]
    public async Task Subuser_rerun_never_deletes_the_key_of_an_existing_connection()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        var key = Assert.Single(h.SendGrid.ApiKeys.Values);
        var connection = Assert.Single(await ConnectionsAsync(tenantId));
        // M2: the connection's config no longer parses (no subuser): refused before any SendGrid call; its live key survives.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
            await Db.ExecAsync(admin, "UPDATE integration.ProviderConnection SET ConfigJson = N'{\"region\":\"Global\"}' WHERE Id = @c", ("@c", connection.Id));
        var calls = h.Fake.Requests.Count;
        var refused = await ActAsync(h, tenantId, "subuser", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.ConnectionConfigInvalid, refused.GetProperty("reasonCode").GetString());
        Assert.Equal(calls, h.Fake.Requests.Count);
        Assert.Equal(key.Id, Assert.Single(h.SendGrid.ApiKeys.Values).Id);
        Assert.DoesNotContain(h.Fake.Requests, r => r.Method == HttpMethod.Delete);
        Assert.Equal(1, Assert.Single(await ConnectionsAsync(tenantId)).SecretVersion);
    }

    [Fact]
    public async Task Failed_rerun_of_done_subdomain_records_the_code_and_stays_done()
    {
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        await GroupLiveOnSubdomainAsync(h, tenantId);
        // M4: a DNS write failure on a re-run: Done, with the code.
        h.Dns.Fail = _ => new DnsZoneException("dns-http-503");
        var dns = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.ServiceUnavailable, ProvisioningFailed);
        Assert.Equal("dns-http-503", dns.GetProperty("reasonCode").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, "dns-http-503"), (step.Status, step.LastError));
        h.Dns.Fail = null;

        // A record out of scope on a re-run: Done, with the code, nothing written.
        var writes = h.Dns.Writes.Count;
        var domain = Assert.Single(h.SendGrid.Domains.Values);
        domain.Records.Add(("dkim3", $"s3._domainkey.other-dealer.{Parent}", "cname", "s3.domainkey.u1.wl.sendgrid.example"));
        var scope = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.UnprocessableEntity, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DnsRecordOutOfScope, scope.GetProperty("reasonCode").GetString());
        step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, SendGridProvisioning.DnsRecordOutOfScope), (step.Status, step.LastError));
        Assert.Equal(writes, h.Dns.Writes.Count);

        // A clean re-run clears it.
        domain.Records.RemoveAt(domain.Records.Count - 1);
        await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Null((await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!.LastError);
    }

    [Fact]
    public async Task Live_email_without_a_sender_says_so()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [], ContactChannel.Email); // email.included and the whole EmailGroup track Done
        var h = await HostAsync();
        await ActAsync(h, tenantId, "subuser", new { });
        // M7: email is live but no rooftop has a sender yet (as for a rooftop added after the subdomain step).
        var resolver = h.Services.GetRequiredService<IMessagingProviderResolver>();
        await using var db = TenantScope.Create(Sql, tenantId);
        var blocked = Assert.IsType<ProviderResolution.Blocked>(await resolver.ResolveAsync(db, tenantId, rooftopA, ContactChannel.Email, default));
        Assert.Equal(SendGateReasons.EmailSenderNotProvisioned, blocked.Reason);
        // Not live (another tenant, nothing Done): still no-connection.
        var (t2, r2, _) = await TenantAsync();
        await ActAsync(h, t2, "subuser", new { });
        await using var db2 = TenantScope.Create(Sql, t2);
        var notLive = Assert.IsType<ProviderResolution.Blocked>(await resolver.ResolveAsync(db2, t2, r2, ContactChannel.Email, default));
        Assert.NotEqual(SendGateReasons.EmailSenderNotProvisioned, notLive.Reason);
    }

    // ---- final fix wave -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reverify_of_a_verified_domain_never_demotes_it()
    {
        // F1 (same class): a re-verify of a live own domain that hits a DMARC look-up timeout or a SendGrid blip records the code and stays Done.
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        await GroupLiveOnSubdomainAsync(h, tenantId);
        var requested = await ActAsync(h, tenantId, "own-domain", new { rooftopId = rooftopA, domain = "fakemotors-a.example" });
        foreach (var r in requested.GetProperty("dnsRecords").EnumerateArray())
            h.SendGrid.ExternalDns[r.GetProperty("host").GetString()!] = r.GetProperty("data").GetString()!;
        h.Dmarc.Publish("fakemotors-a.example");
        await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA });
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);
        async Task AssertLiveAsync(string? lastError)
        {
            foreach (var name in OnboardingSteps.For(OnboardingTrack.EmailRooftopDomain))
                Assert.Equal(OnboardingStepStatus.Done, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, name))!.Status);
            Assert.Equal(lastError, (await StepAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopA, OnboardingSteps.DomainVerified))!.LastError);
            Assert.Equal($"{slugA}@fakemotors-a.example", await SenderAsync(tenantId, rooftopA));
            await using var db = TenantScope.Create(Sql, tenantId);
            Assert.True(await h.Services.GetRequiredService<IChannelLiveStatus>().IsLiveAsync(db, tenantId, rooftopA, ContactChannel.Email, default));
        }
        await AssertLiveAsync(null);

        h.Dmarc.Unavailable["fakemotors-a.example"] = true;
        var timeout = await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.ServiceUnavailable, ProvisioningFailed);
        Assert.Equal(SendGridProvisioning.DmarcUnavailable, timeout.GetProperty("reasonCode").GetString());
        await AssertLiveAsync(SendGridProvisioning.DmarcUnavailable);
        h.Dmarc.Unavailable.Clear();

        h.SendGrid.Intercept = seen => seen.Uri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : null;
        await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA }, HttpStatusCode.ServiceUnavailable, ProvisioningFailed);
        await AssertLiveAsync(SendGridProvisioning.ProviderUnavailableCode);
        h.SendGrid.Intercept = null;

        // A clean re-verify clears the error.
        await ActAsync(h, tenantId, "own-domain/verify", new { rooftopId = rooftopA });
        await AssertLiveAsync(null);
    }

    [Fact]
    public async Task Subdomain_rerun_gives_a_later_rooftop_its_sender_without_demoting()
    {
        // F1b: a rooftop added after the subdomain step gets its From address from a subdomain re-run; the step stays Done throughout.
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        var (_, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var later = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new Rooftop { Id = later, TenantId = tenantId, Name = "Later", DealerCode = "D-" + later.ToString("N")[..8] });
            await db.SaveChangesAsync();
        }
        Assert.Null(await SenderAsync(tenantId, later));
        var before = await SenderAsync(tenantId, rooftopA);

        var rerun = await ActAsync(h, tenantId, "subdomain", new { });
        Assert.Equal("Done", rerun.GetProperty("status").GetString());
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        var (_, slug) = await SlugsAsync(tenantId, later);
        Assert.Equal($"{slug}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, later));
        Assert.Equal(before, await SenderAsync(tenantId, rooftopA));
    }

    [Fact]
    public async Task Webhook_promote_failure_is_left_pending_then_promoted_by_reconciler()
    {
        // F6: SendGrid has the staged key's URL but the promotion failed (not 50044): pending on the Done step, finished by the reconciler.
        var (tenantId, _, _) = await TenantAsync();
        var h = await HostAsync();
        var (connection, _) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var provisioning = h.Services.GetRequiredService<SendGridProvisioning>();
        var routes = h.Services.GetRequiredService<ProviderWebhookRouteService>();
        var key0 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        var webhook = Assert.Single(h.SendGrid.Webhooks.Values);
        try
        {
            provisioning.BeforePromote = _ => throw new InvalidOperationException("simulated promotion failure");
            var pending = await ActAsync(h, tenantId, "subdomain", new { }, HttpStatusCode.Conflict, ProvisioningFailed);
            Assert.Equal(WebhookPromotion.PendingCode, pending.GetProperty("reasonCode").GetString());
        }
        finally
        {
            provisioning.BeforePromote = null;
        }
        var step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, WebhookPromotion.PendingCode), (step.Status, step.LastError));
        Assert.Equal(key0, await routes.GetActiveKeyAsync(tenantId, connection.Id, default));
        Assert.DoesNotContain(key0, webhook.Url!, StringComparison.Ordinal);
        Assert.NotNull(await ReconcileDueAsync(tenantId));

        await ReconcileAsync(h, tenantId);
        var key1 = (await routes.GetActiveKeyAsync(tenantId, connection.Id, default))!;
        Assert.NotEqual(key0, key1);
        Assert.Contains(key1, webhook.Url!, StringComparison.Ordinal);
        step = (await StepAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain))!;
        Assert.Equal((OnboardingStepStatus.Done, (string?)null), (step.Status, step.LastError));
        Assert.Null(WebhookPromotion.Read(step.ConfigJson));
        Assert.Null(await ReconcileDueAsync(tenantId));
    }

    [Fact]
    public async Task From_address_moves_to_an_own_domain_only_when_its_whole_track_is_done()
    {
        // T9: a live step alone (an earlier step set back) does not move the From addresses to the group's own domain.
        var (tenantId, rooftopA, _) = await TenantAsync();
        var h = await HostAsync();
        var (_, tenantSlug) = await GroupLiveOnSubdomainAsync(h, tenantId);
        var service = h.Services.GetRequiredService<OnboardingService>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.IsType<OnboardingWriteResult.Ok>(await service.SetAsync(db, tenantId, OnboardingTrack.EmailGroupDomain, null, OnboardingSteps.DomainRequested,
                OnboardingStepStatus.Done, "fakegroup-t9.example", null, "test", default));
            foreach (var name in new[] { OnboardingSteps.DomainVerified, OnboardingSteps.Live })
                Assert.IsType<OnboardingWriteResult.Ok>(await service.SetAsync(db, tenantId, OnboardingTrack.EmailGroupDomain, null, name, OnboardingStepStatus.Done,
                    null, null, "test", default));
            Assert.IsType<OnboardingWriteResult.Ok>(await service.SetAsync(db, tenantId, OnboardingTrack.EmailGroupDomain, null, OnboardingSteps.DomainVerified,
                OnboardingStepStatus.ActionRequired, null, "domain-not-verified", "test", default));
        }
        await ActAsync(h, tenantId, "subdomain", new { });
        var (_, slugA) = await SlugsAsync(tenantId, rooftopA);
        Assert.Equal($"{slugA}@{tenantSlug}.{Parent}", await SenderAsync(tenantId, rooftopA));
    }
}
