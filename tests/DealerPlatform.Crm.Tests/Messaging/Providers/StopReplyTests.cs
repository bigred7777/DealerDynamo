using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Tests.Messaging.Twilio;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Providers;

/// <summary>
/// Plan 6 Task 2: staff change a Twilio connection's "provider handles STOP replies" setting after it was created
/// (<c>POST /ops/tenants/{tenantId}/connections/{connectionId}/stop-reply</c>): a JSON boolean in the connection's config and nothing else,
/// with a reason, If-Match, an <c>Ops:</c> audit row only when the value changes, for platform-owned and dealer-owned Twilio connections alike
/// (never SendGrid, never a Disabled connection); the next STOP confirmation follows the new value; both connection lists show it. Every
/// credential here is obviously fake (the repo is public).
/// </summary>
[Collection("platform")]
public sealed class StopReplyTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Eastern = "Eastern Standard Time";
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string Conflict = "https://dealer-platform/errors/conflict";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string Reason = "Ticket 4410: Twilio keeps answering STOP for this dealer";
    private const string Action = "Ops:SetProviderHandlesStopReply";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>12:00 EDT: inside the default 08:00-21:00 window.</summary>
    private static readonly DateTime Noon = new(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);

    private readonly ApiFactory _api = new(platform);
    private readonly List<string> _seen = [];

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- doubles (as in TwilioCallbackTests)

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { ["TimeZone"] = Eastern }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed class RecordingSms : ISmsProvider
    {
        public int Sends;

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Interlocked.Increment(ref Sends);
            return Task.FromResult(new ProviderSendResult("SMtest" + Guid.NewGuid().ToString("N")[..26]));
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No email expected.");
    }

    private static SystemSmsSender SystemTexts(TimeProvider time, ISmsProvider twilio)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhooks:PublicBaseUrl"] = ApiFactory.WebhooksPublicBaseUrl }).Build();
        var resolver = CrmTestData.Resolver(new FakeSettings(), time, new LoggingSmsProvider(NullLogger<LoggingSmsProvider>.Instance), new NoEmail(),
            new MessagingProviderOptions(), new ServiceCollection().AddKeyedSingleton(ProviderKind.Twilio, twilio).BuildServiceProvider(), config);
        var revocations = new RevocationService(new CustomerService(time), new FakeSettings(), new NoOpEnrollmentStopper(), time,
            NullLogger<RevocationService>.Instance);
        return new SystemSmsSender(resolver, revocations, CrmTestData.Usage(new FakeSettings()), new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);
    }

    // ---------------------------------------------------------------- helpers

    private ProviderConnectionService Connections => _api.Services.GetRequiredService<ProviderConnectionService>();

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private async Task<(JsonElement Body, HttpResponseMessage Response)> SendAsync(
        HttpClient client, HttpMethod method, string path, object? body, HttpStatusCode expected, string? problemType = null, string? ifMatch = null,
        Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = body is string raw ? new StringContent(raw, System.Text.Encoding.UTF8, "application/json") : JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        _seen.Add($"{(int)response.StatusCode} {response.Headers} {response.Content.Headers} {text}");
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}"
            + (response.StatusCode == HttpStatusCode.InternalServerError
                ? "\n" + string.Join("\n", _api.Logs.Entries.Where(e => e.Exception is not null).Select(e => e.Exception![..Math.Min(e.Exception!.Length, 3000)]))
                : ""));
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        if (problemType is not null)
            Assert.Equal(problemType, json.GetProperty("type").GetString());
        return (json, response);
    }

    private static string ETag(HttpResponseMessage response) => response.Headers.ETag?.Tag ?? throw new InvalidOperationException("no ETag");

    private static string StopReplyPath(Guid tenantId, Guid connectionId) => $"/ops/tenants/{tenantId}/connections/{connectionId}/stop-reply";

    private Task<(JsonElement Body, HttpResponseMessage Response)> SetAsync(
        Operator op, Guid tenantId, Guid connectionId, object body, string? ifMatch, HttpStatusCode expected = HttpStatusCode.NoContent,
        string? problemType = null, Guid? impersonate = null) =>
        SendAsync(op.Client, HttpMethod.Post, StopReplyPath(tenantId, connectionId), body, expected, problemType, ifMatch, impersonate);

    private async Task<JsonElement> OpsViewAsync(Operator op, Guid tenantId, Guid connectionId)
    {
        var (list, _) = await SendAsync(op.Client, HttpMethod.Get, $"/ops/tenants/{tenantId}/connections", null, HttpStatusCode.OK);
        return list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == connectionId);
    }

    private static string IfMatchOf(JsonElement view) => "\"" + view.GetProperty("rowVersion").GetString() + "\"";

    private async Task<ProviderConnection> RowAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == connectionId);
    }

    private async Task<string> CurrentETagAsync(Guid tenantId, Guid connectionId) => IfMatch.ETag((await RowAsync(tenantId, connectionId)).RowVersion);

    /// <summary>The <c>Ops:SetProviderHandlesStopReply</c> rows of a connection: (AfterJson, Reason).</summary>
    private async Task<List<(string After, string? Reason)>> OpsAuditAsync(Guid tenantId, Guid connectionId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (await Db.QueryAsync(admin,
                "SELECT AfterJson, Reason FROM platform.AuditLog WHERE TenantId = @t AND EntityId = @c AND Action = @a ORDER BY At",
                ("@t", tenantId), ("@c", connectionId), ("@a", Action)))
            .Select(r => ((string)r[0]!, (string?)r[1])).ToList();
    }

    private async Task<string> AuditTrailAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N''), ISNULL(Reason, N'') FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        return string.Join("\n", rows.Select(r => string.Join(" | ", r)));
    }

    /// <summary>The config as a sorted list of (name, raw JSON) pairs, without <c>providerHandlesStopReply</c>.</summary>
    private static List<string> OtherMembers(string configJson) =>
        JsonDocument.Parse(configJson).RootElement.EnumerateObject().Where(p => p.Name != "providerHandlesStopReply")
            .Select(p => p.Name + "=" + p.Value.GetRawText()).Order(StringComparer.Ordinal).ToList();

    private static JsonValueKind StopReplyKind(string configJson) =>
        JsonDocument.Parse(configJson).RootElement.TryGetProperty("providerHandlesStopReply", out var v) ? v.ValueKind : JsonValueKind.Undefined;

    private async Task GrantAsync(Guid tenantId, string key)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, "true", CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test grant", default));
    }

    /// <summary>A Draft connection made through the service (dp_app); returns its id.</summary>
    private async Task<Guid> ConnectionAsync(Guid tenantId, ProviderKind provider, object config, ConnectionOwnership ownership = ConnectionOwnership.Platform)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var channel = provider == ProviderKind.SendGrid ? ProviderChannel.Email : ProviderChannel.Sms;
        var result = await Connections.CreateAsync(db, tenantId, null, provider, channel,
            JsonDocument.Parse(JsonSerializer.Serialize(config)).RootElement, ownership, default);
        return Assert.IsType<ConnectionWriteResult.Ok>(result).ConnectionId;
    }

    private static readonly string[] Secrets = [TwilioTenant.Token, "fake-twilio-token"];

    /// <summary>As the admin login in the tenant's session (bypasses the service's validation; the table's CHECK still applies).</summary>
    private async Task AdminExecAsync(Guid tenantId, string sql, params (string Name, object Value)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(admin, sql, args);
    }

    /// <summary>The operator log lines that report a stop-reply change on the connection.</summary>
    private int ChangeLogCount(Guid connectionId) => _api.Logs.Entries.Count(e =>
        e.AllText.Contains("SetProviderHandlesStopReply", StringComparison.Ordinal) && e.AllText.Contains(connectionId.ToString(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A STOP from a new phone to the tenant's number, then the consumer's send of the confirmation it requested.</summary>
    private async Task<(int Sends, SystemSmsRequest Row)> StopAsync(TwilioTenant t)
    {
        var phone = TwilioTenant.FictionalPhone();
        var response = await PostInboundAsync(t, phone, "STOP");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            consentId = await db.Set<ContactConsent>()
                .Where(c => c.ContactPoint == phone && c.Status == ConsentStatus.OptOut).Select(c => c.Id).SingleAsync();

        var twilio = new RecordingSms();
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            await SystemTexts(new FixedTime(Noon), twilio).SendAsync(db,
                new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, t.RooftopId, ConsentId: consentId), Ct);
        await using (var db = TenantScope.Create(Sql, t.TenantId))
            return (twilio.Sends, await db.Set<SystemSmsRequest>().AsNoTracking()
                .SingleAsync(r => r.Kind == SystemSmsKinds.OptOutConfirmation && r.To == phone));
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Stop_reply_can_be_changed_with_reason_and_is_audited()
    {
        var op = await OperatorAsync();

        // A platform-owned, active Twilio connection created with the setting off.
        var t = await TwilioTenant.CreateAsync(_api, Sql, providerHandlesStopReply: false);
        var before = await RowAsync(t.TenantId, t.ConnectionId);
        var view = await OpsViewAsync(op, t.TenantId, t.ConnectionId);
        Assert.False(view.GetProperty("providerHandlesStopReply").GetBoolean());

        var (_, on) = await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = "  " + Reason + "  " }, IfMatchOf(view));
        var after = await RowAsync(t.TenantId, t.ConnectionId);
        Assert.Equal(IfMatch.ETag(after.RowVersion), ETag(on));
        Assert.Equal(JsonValueKind.True, StopReplyKind(after.ConfigJson));
        // Only that member changed: every other config member, the secret, the status and the ownership are untouched.
        Assert.Equal(OtherMembers(before.ConfigJson), OtherMembers(after.ConfigJson));
        Assert.Equal((before.SecretVersion, before.SecretHint, before.SecretSetAt, before.Status, before.Ownership),
            (after.SecretVersion, after.SecretHint, after.SecretSetAt, after.Status, after.Ownership));
        Assert.True((await OpsViewAsync(op, t.TenantId, t.ConnectionId)).GetProperty("providerHandlesStopReply").GetBoolean());

        var audit = Assert.Single(await OpsAuditAsync(t.TenantId, t.ConnectionId));
        var details = JsonDocument.Parse(audit.After).RootElement;
        Assert.Equal(op.AccountId.ToString(), details.GetProperty("Operator").GetString(), ignoreCase: true);
        Assert.False(details.GetProperty("OldValue").GetBoolean());
        Assert.True(details.GetProperty("NewValue").GetBoolean());
        Assert.Equal(Reason, details.GetProperty("Reason").GetString());
        Assert.Equal(Reason, audit.Reason);

        // The same value again: 204 with the current ETag, a reason still required, no new audit row and no "changed" log line.
        Assert.Equal(1, ChangeLogCount(t.ConnectionId));
        var (_, same) = await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = "Checking it is still on" }, ETag(on));
        Assert.Equal(await CurrentETagAsync(t.TenantId, t.ConnectionId), ETag(same));
        Assert.Equal(ETag(on), ETag(same));
        Assert.Single(await OpsAuditAsync(t.TenantId, t.ConnectionId));
        Assert.Equal(1, ChangeLogCount(t.ConnectionId));
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true }, ETag(same), HttpStatusCode.BadRequest, ValidationFailed);

        // Back off: audited the other way round.
        var (_, off) = await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = false, reason = "Twilio Support disabled its STOP handling" },
            ETag(same));
        Assert.Equal(JsonValueKind.False, StopReplyKind((await RowAsync(t.TenantId, t.ConnectionId)).ConfigJson));
        Assert.Equal(await CurrentETagAsync(t.TenantId, t.ConnectionId), ETag(off));
        var rows = (await OpsAuditAsync(t.TenantId, t.ConnectionId)).Select(r => JsonDocument.Parse(r.After).RootElement).ToList();
        Assert.Equal(2, rows.Count);
        var second = rows.Single(r => r.GetProperty("OldValue").GetBoolean());
        Assert.False(second.GetProperty("NewValue").GetBoolean());

        // A dealer-owned Twilio connection whose config never had the member: it gains a JSON boolean, nothing else changes.
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Stop");
        await GrantAsync(tenantId, EntitlementKeys.SmsDealerOwnedAccount);
        var dealer = await ConnectionAsync(tenantId, ProviderKind.Twilio, new { accountSid = "FAKEDEALERACCOUNT0001", region = "Us1" }, ConnectionOwnership.Dealer);
        // As verification and provisioning leave it: the verified account, a number and a nested object (written directly, as those paths do).
        await AdminExecAsync(tenantId, "UPDATE integration.ProviderConnection SET ConfigJson = @c WHERE Id = @id",
            ("@c", """{"accountSid":"FAKEDEALERACCOUNT0001","region":"Us1","verifiedAccountRef":"FAKEDEALERACCOUNT0001","retryLimit":3,"ratio":0.5,"routing":{"weights":[1,"two",{"deep":true}],"note":null}}"""),
            ("@id", dealer));
        var dealerBefore = await RowAsync(tenantId, dealer);
        Assert.Equal(JsonValueKind.Undefined, StopReplyKind(dealerBefore.ConfigJson));
        Assert.Equal(6, OtherMembers(dealerBefore.ConfigJson).Count);
        var dealerView = await OpsViewAsync(op, tenantId, dealer);
        Assert.False(dealerView.GetProperty("providerHandlesStopReply").GetBoolean());
        await SetAsync(op, tenantId, dealer, new { providerHandlesStopReply = true, reason = Reason }, IfMatchOf(dealerView));
        var dealerAfter = await RowAsync(tenantId, dealer);
        Assert.Equal(JsonValueKind.True, StopReplyKind(dealerAfter.ConfigJson));
        Assert.Equal(OtherMembers(dealerBefore.ConfigJson), OtherMembers(dealerAfter.ConfigJson));
        Assert.Equal((ProviderConnectionStatus.Draft, ConnectionOwnership.Dealer), (dealerAfter.Status, dealerAfter.Ownership));
        Assert.Single(await OpsAuditAsync(tenantId, dealer));

        // A Disabled connection: 409 connection-disabled, unchanged.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.IsType<ConnectionWriteResult.Ok>(await Connections.SetStatusAsync(db, dealer, ProviderConnectionStatus.Disabled, null, default));
        var (refused, _) = await SetAsync(op, tenantId, dealer, new { providerHandlesStopReply = false, reason = Reason },
            await CurrentETagAsync(tenantId, dealer), HttpStatusCode.Conflict, Conflict);
        Assert.Equal(ProviderConnectionService.ConnectionDisabled, refused.GetProperty("reasonCode").GetString());
        Assert.Equal(JsonValueKind.True, StopReplyKind((await RowAsync(tenantId, dealer)).ConfigJson));

        // Impersonation is refused, like every /ops route.
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = Reason }, ETag(off), HttpStatusCode.Forbidden, Forbidden,
            impersonate: t.TenantId);
        Assert.Equal(JsonValueKind.False, StopReplyKind((await RowAsync(t.TenantId, t.ConnectionId)).ConfigJson));

        // Nothing secret anywhere.
        foreach (var text in _seen.Append(await AuditTrailAsync(t.TenantId)).Append(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText))))
            foreach (var secret in Secrets)
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Stop_reply_refused_for_sendgrid()
    {
        var op = await OperatorAsync();
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Stop");
        var sendGrid = await ConnectionAsync(tenantId, ProviderKind.SendGrid, new { subuser = "fake-subuser" });
        var before = await RowAsync(tenantId, sendGrid);

        var (problem, _) = await SetAsync(op, tenantId, sendGrid, new { providerHandlesStopReply = true, reason = Reason }, IfMatch.ETag(before.RowVersion),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("providerHandlesStopReply", out _));
        var after = await RowAsync(tenantId, sendGrid);
        Assert.Equal((before.ConfigJson, Convert.ToBase64String(before.RowVersion)), (after.ConfigJson, Convert.ToBase64String(after.RowVersion)));
        Assert.Empty(await OpsAuditAsync(tenantId, sendGrid));

        // An unknown connection: 404.
        await SetAsync(op, tenantId, Guid.NewGuid(), new { providerHandlesStopReply = true, reason = Reason }, "\"AAAAAAAAAAA=\"", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Stop_reply_needs_if_match_and_reason()
    {
        var op = await OperatorAsync();
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var etag = await CurrentETagAsync(t.TenantId, t.ConnectionId);

        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = Reason }, null, HttpStatusCode.PreconditionRequired,
            PreconditionRequired);
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = Reason }, "\"AAAAAAAAAAA=\"", HttpStatusCode.PreconditionFailed,
            PreconditionFailed);
        foreach (var reason in new[] { null, "", "   ", new string('r', 501) })
        {
            var (problem, _) = await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason }, etag, HttpStatusCode.BadRequest,
                ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("reason", out _));
        }

        // A missing (or null) value never means false.
        foreach (var body in new object[] { new { reason = Reason }, """{"providerHandlesStopReply":null,"reason":"Ticket 1"}""" })
        {
            var (problem, _) = await SetAsync(op, t.TenantId, t.ConnectionId, body, etag, HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("providerHandlesStopReply", out _));
        }

        var row = await RowAsync(t.TenantId, t.ConnectionId);
        Assert.Equal(etag, IfMatch.ETag(row.RowVersion));
        Assert.Equal(JsonValueKind.False, StopReplyKind(row.ConfigJson));
        Assert.Empty(await OpsAuditAsync(t.TenantId, t.ConnectionId));

        // Exactly 500 characters (after trimming) is accepted.
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = " " + new string('r', 500) + " " }, etag);
    }

    [Fact]
    public async Task Stop_reply_change_is_used_by_the_next_stop_confirmation()
    {
        var op = await OperatorAsync();
        var t = await TwilioTenant.CreateAsync(_api, Sql, providerHandlesStopReply: false);

        // Switched on through the endpoint: Twilio answers STOP, so ours is not sent.
        var (_, on) = await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = Reason },
            await CurrentETagAsync(t.TenantId, t.ConnectionId));
        var suppressed = await StopAsync(t);
        Assert.Equal(0, suppressed.Sends);
        Assert.Equal((SystemSmsSender.ProviderHandlesStopReplyReason, (DateTime?)null), (suppressed.Row.FailureReason, suppressed.Row.SentAt));

        // Switched off again: the next STOP gets our confirmation.
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = false, reason = "Twilio Support disabled its STOP handling" }, ETag(on));
        var sent = await StopAsync(t);
        Assert.Equal(1, sent.Sends);
        Assert.NotNull(sent.Row.SentAt);
    }

    [Fact]
    public async Task Stop_reply_legacy_string_is_rewritten_as_a_boolean()
    {
        var op = await OperatorAsync();
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        // An old config holding the STRING "true": the senders read it as off, and so does the list.
        await AdminExecAsync(t.TenantId, "UPDATE integration.ProviderConnection SET ConfigJson = JSON_MODIFY(ConfigJson, '$.providerHandlesStopReply', N'true') WHERE Id = @id",
            ("@id", t.ConnectionId));
        Assert.Equal(JsonValueKind.String, StopReplyKind((await RowAsync(t.TenantId, t.ConnectionId)).ConfigJson));
        var view = await OpsViewAsync(op, t.TenantId, t.ConnectionId);
        Assert.False(view.GetProperty("providerHandlesStopReply").GetBoolean());
        Assert.Equal(1, (await StopAsync(t)).Sends);

        // Setting true writes a real boolean (a change: audited from false), and the list and the sender now agree on "on".
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = true, reason = Reason }, IfMatchOf(view));
        Assert.Equal(JsonValueKind.True, StopReplyKind((await RowAsync(t.TenantId, t.ConnectionId)).ConfigJson));
        var audit = JsonDocument.Parse(Assert.Single(await OpsAuditAsync(t.TenantId, t.ConnectionId)).After).RootElement;
        Assert.Equal((false, true), (audit.GetProperty("OldValue").GetBoolean(), audit.GetProperty("NewValue").GetBoolean()));
        Assert.True((await OpsViewAsync(op, t.TenantId, t.ConnectionId)).GetProperty("providerHandlesStopReply").GetBoolean());
        var suppressed = await StopAsync(t);
        Assert.Equal((0, SystemSmsSender.ProviderHandlesStopReplyReason), (suppressed.Sends, suppressed.Row.FailureReason));
    }

    [Fact]
    public async Task Stop_reply_refused_for_unreadable_config()
    {
        // The table's CHECK keeps such configs out; the write path must still refuse them cleanly (400, never a 500, nothing tracked). The test
        // switches the CHECK off inside its own transaction (rolled back at the end) and calls the service on that connection.
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        await using var db = TenantScope.Create(Sql, t.TenantId, connectionString: Sql.AdminConnectionString);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE integration.ProviderConnection NOCHECK CONSTRAINT CK_ProviderConnection_ConfigJson");
        foreach (var bad in new[] { "[]", "\"on\"", "{not json" })
        {
            await db.Database.ExecuteSqlAsync($"UPDATE integration.ProviderConnection SET ConfigJson = {bad} WHERE Id = {t.ConnectionId}");
            var row = await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == t.ConnectionId);
            Assert.False(ProviderConnectionService.ProviderHandlesStopReplyOf(row)); // the readers treat it as off

            var result = await Connections.SetProviderHandlesStopReplyAsync(db, t.ConnectionId, true, Reason, row.RowVersion, "test-operator", Ct);
            Assert.Equal("config", Assert.IsType<ConnectionWriteResult.Invalid>(result).Field);
            Assert.Empty(db.ChangeTracker.Entries<ProviderConnection>());
            var after = await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == t.ConnectionId);
            Assert.Equal((bad, Convert.ToBase64String(row.RowVersion)), (after.ConfigJson, Convert.ToBase64String(after.RowVersion)));
        }
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Connection_lists_show_the_stop_reply_flag()
    {
        var op = await OperatorAsync();
        var t = await TwilioTenant.CreateAsync(_api, Sql, providerHandlesStopReply: true);
        var sendGrid = await ConnectionAsync(t.TenantId, ProviderKind.SendGrid, new { subuser = "fake-subuser" });

        // Ops: a boolean for the Twilio connection, null for SendGrid.
        Assert.True((await OpsViewAsync(op, t.TenantId, t.ConnectionId)).GetProperty("providerHandlesStopReply").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await OpsViewAsync(op, t.TenantId, sendGrid)).GetProperty("providerHandlesStopReply").ValueKind);

        // The dealer's admin view: the same, for the managed Twilio connection too (a setting, not a secret).
        var admin = await TestSignIn.CreateAsync(Sql, _api.NewClient, t.TenantId, _api.Time, displayName: "Stella Admin");
        Guid[] rooftops;
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t.TenantId))
            rooftops = (await Db.QueryAsync(conn, "SELECT Id FROM platform.Rooftop WHERE TenantId = @t", ("@t", t.TenantId))).Select(r => (Guid)r[0]!).ToArray();
        await CrmTestData.GrantAsync(Sql, t.TenantId, admin.UserId, ReferenceData.RoleTemplates.Single(x => x.Code == "GroupAdmin").Permissions, rooftops);
        var (list, _) = await SendAsync(admin.Client, HttpMethod.Get, "/api/admin/connections", null, HttpStatusCode.OK);
        JsonElement Item(Guid id) => list.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id);
        Assert.True(Item(t.ConnectionId).GetProperty("providerHandlesStopReply").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Item(sendGrid).GetProperty("providerHandlesStopReply").ValueKind);

        // After a change both lists follow.
        await SetAsync(op, t.TenantId, t.ConnectionId, new { providerHandlesStopReply = false, reason = Reason }, await CurrentETagAsync(t.TenantId, t.ConnectionId));
        Assert.False((await OpsViewAsync(op, t.TenantId, t.ConnectionId)).GetProperty("providerHandlesStopReply").GetBoolean());
        (list, _) = await SendAsync(admin.Client, HttpMethod.Get, "/api/admin/connections", null, HttpStatusCode.OK);
        Assert.False(Item(t.ConnectionId).GetProperty("providerHandlesStopReply").GetBoolean());
    }

    /// <summary>An inbound text to the tenant's Twilio number, signed as Twilio signs it.</summary>
    private async Task<HttpResponseMessage> PostInboundAsync(TwilioTenant t, string from, string body)
    {
        var sid = "SMtest" + Guid.NewGuid().ToString("N")[..26];
        var path = TwilioSmsProvider.InboundPath(t.RouteKey);
        var form = new Dictionary<string, string>
        {
            ["AccountSid"] = DealerPlatform.Testing.Api.FakeProviders.FakeTwilio.AccountSid, ["MessageSid"] = sid, ["SmsSid"] = sid, ["From"] = from,
            ["To"] = t.Number, ["Body"] = body, ["NumMedia"] = "0", ["NumSegments"] = "1", ["ApiVersion"] = "2010-04-01",
        };
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.TryAddWithoutValidation(TwilioSignature.HeaderName, TwilioSignature.Compute(t.AuthToken, ApiFactory.WebhooksPublicBaseUrl + path, form));
        return await _api.NewClient().SendAsync(request);
    }
}
