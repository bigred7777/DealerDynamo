using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 5 Task 6: impersonation sessions (<c>/ops/tenants/{id}/impersonation</c>) and the scoped writes they allow: only on endpoints marked
/// <see cref="ImpersonatedWriteMetadata"/>, only with a live session of the calling operator for the header tenant, attributed to the
/// operator on every audit row. The bare <c>X-Impersonate-Tenant</c> header stays read-only.
/// </summary>
[Collection("platform")]
public sealed class ImpersonationSessionTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string TenantClosed = "https://dealer-platform/errors/tenant-closed";
    private const string ImpersonationExpired = "https://dealer-platform/errors/impersonation-expired";
    private const string ImpersonateHeader = "X-Impersonate-Tenant";
    private const string SessionHeader = "X-Impersonation-Session";
    private const string Reason = "Ticket 4417: dealer asked support to fix the SMS sender name";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(Guid TenantId, Guid RooftopId)> TenantAsync() =>
        await TestData.SeedTenantAsync(Sql, "ImpSession " + Guid.NewGuid().ToString("N")[..10]);

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static HttpRequestMessage Request(
        HttpMethod method, string path, Guid? impersonate = null, string? session = null, object? body = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        if (session is not null)
            request.Headers.TryAddWithoutValidation(SessionHeader, session);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static Task<HttpResponseMessage> PutSenderNameAsync(HttpClient client, Guid tenantId, Guid rooftopId, string value, string? session, string? ifMatch = null) =>
        client.SendAsync(Request(HttpMethod.Put, $"/api/settings/{SettingKeys.SmsSenderName}", tenantId, session, new { rooftopId, value }, ifMatch));

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string? type = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        if (type is not null)
            Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
    }

    private static async Task<(Guid SessionId, DateTime ExpiresAt)> StartAsync(Operator op, Guid tenantId, string reason = Reason)
    {
        var started = await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/impersonation", new { reason }), HttpStatusCode.Created);
        return (started.GetProperty("sessionId").GetGuid(), started.GetProperty("expiresAt").GetDateTime().ToUniversalTime());
    }

    private DateTime Now => _api.Time.GetUtcNow().UtcDateTime;

    private async Task<int> SenderNameRowsAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return Convert.ToInt32(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE TenantId = @t AND [Key] = @k",
            ("@t", tenantId), ("@k", SettingKeys.SmsSenderName)));
    }

    private sealed record AuditRow(string Action, string EntityType, Guid? UserId, string? ActorTier, string? Reason, string? OperatorSubject, Guid? SessionId, string? AfterJson);

    private async Task<List<AuditRow>> AuditAsync(Guid tenantId, string? action = null, string? entityType = null)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT Action, EntityType, UserId, ActorTier, Reason, OperatorSubject, ImpersonationSessionId, AfterJson FROM platform.AuditLog "
            + "WHERE TenantId = @t AND (@a IS NULL OR Action = @a) AND (@e IS NULL OR EntityType = @e) ORDER BY At, Id",
            ("@t", tenantId), ("@a", (object?)action ?? DBNull.Value), ("@e", (object?)entityType ?? DBNull.Value));
        return rows.Select(r => new AuditRow((string)r[0]!, (string)r[1]!, (Guid?)r[2], (string?)r[3], (string?)r[4], (string?)r[5], (Guid?)r[6], (string?)r[7])).ToList();
    }

    [Fact]
    public async Task Bare_header_is_still_read_only()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();

        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Main Street", session: null), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await SenderNameRowsAsync(t));
        Assert.Single(await AuditAsync(t, "Impersonate"));
        // Without a session the settings (crm.configure) are not even readable: the bare header holds only the read set.
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/api/settings", t)), HttpStatusCode.Forbidden, Forbidden);

        // A live session of this operator does not change what the bare header may do.
        await StartAsync(op, t);
        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Main Street", session: null), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await SenderNameRowsAsync(t));
    }

    [Fact]
    public async Task Session_allows_dealer_tier_setting_write()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);
        var session = sessionId.ToString("D");

        // The session's permissions include crm.configure: the settings are readable as the dealer sees them.
        var list = await JsonAsync(await op.Client.SendAsync(Request(HttpMethod.Get, $"/api/settings?rooftopId={rooftop}", t, session)));
        Assert.Contains(list.EnumerateArray(), e => e.GetProperty("key").GetString() == SettingKeys.SmsSenderName && e.GetProperty("editable").GetBoolean());

        var created = await PutSenderNameAsync(op.Client, t, rooftop, "Main Street Motors", session);
        await ExpectAsync(created, HttpStatusCode.NoContent);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal("Main Street Motors", await Db.ScalarAsync(admin,
                "SELECT Value FROM platform.TenantSetting WHERE TenantId = @t AND RooftopId = @r AND [Key] = @k", ("@t", t), ("@r", rooftop), ("@k", SettingKeys.SmsSenderName)));

        var row = Assert.Single(await AuditAsync(t, entityType: nameof(TenantSetting)), r => r.Action == "Insert" && r.AfterJson!.Contains("Main Street Motors", StringComparison.Ordinal));
        Assert.Equal(("Operator", Reason, op.AccountId.ToString("D"), (Guid?)sessionId, (Guid?)null),
            (row.ActorTier, row.Reason, row.OperatorSubject?.ToLowerInvariant(), row.SessionId, row.UserId));

        // An update still needs If-Match (428 without, 412 stale), as for the dealer.
        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Changed", session), HttpStatusCode.PreconditionRequired);
        await ExpectAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Changed", session, created.Headers.ETag!.Tag), HttpStatusCode.NoContent);
        var update = Assert.Single(await AuditAsync(t, "Update", nameof(TenantSetting)));
        Assert.Equal(("Operator", Reason, (Guid?)sessionId), (update.ActorTier, update.Reason, update.SessionId));
    }

    [Fact]
    public async Task Session_cannot_write_operator_tier_setting()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);

        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Put, $"/api/settings/{SettingKeys.CampaignAudienceScope}", t, sessionId.ToString("D"),
            new { value = "Group" })), HttpStatusCode.Forbidden, Forbidden);
        Assert.Empty(await AuditAsync(t, entityType: nameof(TenantSetting)));
    }

    [Fact]
    public async Task Session_cannot_write_unmarked_endpoint()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);
        var session = sessionId.ToString("D");

        // crm.configure is in the session's permission set, but the endpoint is not marked for impersonated writes.
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Post, "/api/crm/templates", t, session,
            new { rooftopId = rooftop, name = "Imp", channel = "Email", subject = "Hi", body = "Hello" })), HttpStatusCode.Forbidden, Forbidden);
        // Nor a route that does not exist, nor a GET-only test endpoint called with another method.
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Post, "/api/no-such-route", t, session, new { })), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Delete, $"/api/settings/{SettingKeys.SmsSenderName}", t, session)), HttpStatusCode.Forbidden, Forbidden);

        // GET endpoints that write anyway pass the middleware (a GET with a valid session is allowed), but the write guard refuses: the
        // endpoint is not marked, session or not.
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/test/impersonated-write", t, session)), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/test/impersonated-bulk-write", t, session)), HttpStatusCode.Forbidden, Forbidden);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM crm.MessageTemplate WHERE TenantId = @t", ("@t", t))));
        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM service.PayType WHERE TenantId = @t", ("@t", t))));
        Assert.Equal(5, (await AuditAsync(t, "Impersonate")).Count);
    }

    [Fact]
    public void Impersonation_write_guard_refuses_on_its_own_evidence()
    {
        static void Save(RequestTenantContext request, Endpoint? endpoint)
        {
            var http = new DefaultHttpContext();
            http.SetEndpoint(endpoint);
            var guard = new ImpersonationWriteGuard(request, new HttpContextAccessor { HttpContext = http });
            guard.SavingChanges(null!, default);
        }

        var marked = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(ImpersonatedWriteMetadata.Instance), "marked");
        var unmarked = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "unmarked");

        var withSession = new RequestTenantContext();
        withSession.SetImpersonation(Guid.NewGuid(), "operator", Guid.NewGuid(), "reason");
        Save(withSession, marked); // the one combination that may write
        Assert.Throws<ImpersonationReadOnlyException>(() => Save(withSession, unmarked));
        Assert.Throws<ImpersonationReadOnlyException>(() => Save(withSession, null));

        var bare = new RequestTenantContext();
        bare.SetImpersonation(Guid.NewGuid(), "operator", null, null);
        Assert.Throws<ImpersonationReadOnlyException>(() => Save(bare, marked));
        Assert.Throws<ImpersonationReadOnlyException>(() => Save(bare, unmarked));
    }

    public static TheoryData<string> InvalidSessions => ["expired", "ended", "other-operator", "other-tenant", "malformed-n", "malformed-text", "unknown", "two-values"];

    [Theory]
    [MemberData(nameof(InvalidSessions))]
    public async Task Session_must_match_operator_tenant_and_be_live(string kind)
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        string session;
        switch (kind)
        {
            case "expired":
                session = (await StartAsync(op, t)).SessionId.ToString("D");
                _api.Time.Advance(ImpersonationSessions.DefaultLifetime + TimeSpan.FromSeconds(1));
                break;
            case "ended":
                var ended = (await StartAsync(op, t)).SessionId;
                await ExpectAsync(await op.Client.DeleteAsync($"/ops/tenants/{t}/impersonation/{ended}"), HttpStatusCode.NoContent);
                session = ended.ToString("D");
                break;
            case "other-operator":
                session = (await StartAsync(await OperatorAsync(), t)).SessionId.ToString("D");
                break;
            case "other-tenant":
                var (other, _) = await TenantAsync();
                session = (await StartAsync(op, other)).SessionId.ToString("D");
                break;
            case "malformed-n":
                session = (await StartAsync(op, t)).SessionId.ToString("N");
                break;
            case "malformed-text":
                await StartAsync(op, t);
                session = "not-a-session";
                break;
            case "unknown":
                await StartAsync(op, t);
                session = Guid.NewGuid().ToString("D");
                break;
            case "two-values":
                var live = (await StartAsync(op, t)).SessionId.ToString("D");
                session = live + "," + live;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Main Street", session), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await SenderNameRowsAsync(t));
        Assert.Single(await AuditAsync(t, "Impersonate"));
        // A GET with a session header that is not valid is refused as well (never silently treated as the bare header).
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/api/settings", t, session)), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Session_header_without_impersonation_header_is_refused()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Put, $"/api/settings/{SettingKeys.SmsSenderName}", null, sessionId.ToString("D"),
            new { rooftopId = rooftop, value = "x" })), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/ops/tenants", null, sessionId.ToString("D"))), HttpStatusCode.Forbidden, Forbidden);

        // A tenant user sending it is refused too.
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        await ProblemAsync(await user.Client.SendAsync(Request(HttpMethod.Get, "/api/me", null, sessionId.ToString("D"))), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await SenderNameRowsAsync(t));
        Assert.Empty(await AuditAsync(t, "Impersonate"));
    }

    [Fact]
    public async Task Renew_extends_to_at_most_eight_hours()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();
        var started = Now;
        var (sessionId, expiresAt) = await StartAsync(op, t);
        Assert.InRange(expiresAt, started.AddMinutes(30).AddSeconds(-5), Now.AddMinutes(30).AddSeconds(5));

        _api.Time.Advance(TimeSpan.FromMinutes(20));
        var renewed = (await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{sessionId}/renew", new { }))).GetProperty("expiresAt").GetDateTime().ToUniversalTime();
        Assert.InRange(renewed, Now.AddMinutes(30).AddSeconds(-5), Now.AddMinutes(30).AddSeconds(5));

        // Another operator cannot renew it.
        var other = await OperatorAsync();
        await ProblemAsync(await other.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{sessionId}/renew", new { }), HttpStatusCode.Forbidden, Forbidden);

        // Near the maximum: capped at 8 hours after the start.
        _api.Time.Advance(TimeSpan.FromHours(7) + TimeSpan.FromMinutes(25));
        renewed = (await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{sessionId}/renew", new { }))).GetProperty("expiresAt").GetDateTime().ToUniversalTime();
        Assert.True(renewed < Now.AddMinutes(30), "capped below now + 30 min");
        Assert.InRange(renewed, started.AddHours(8).AddSeconds(-5), started.AddHours(8).AddSeconds(5));

        // Past the maximum: 409.
        _api.Time.Advance(TimeSpan.FromMinutes(20));
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{sessionId}/renew", new { }), HttpStatusCode.Conflict, ImpersonationExpired);
        Assert.Equal(2, (await AuditAsync(t, "Ops:ImpersonationRenew")).Count);

        // Unknown session: 404.
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{Guid.NewGuid()}/renew", new { }), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Renew_after_end_is_409()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);
        await ExpectAsync(await op.Client.DeleteAsync($"/ops/tenants/{t}/impersonation/{sessionId}"), HttpStatusCode.NoContent);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation/{sessionId}/renew", new { }), HttpStatusCode.Conflict, ImpersonationExpired);
        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "x", sessionId.ToString("D")), HttpStatusCode.Forbidden, Forbidden);
        // Ending again changes nothing.
        await ExpectAsync(await op.Client.DeleteAsync($"/ops/tenants/{t}/impersonation/{sessionId}"), HttpStatusCode.NoContent);
        Assert.Single(await AuditAsync(t, "Ops:ImpersonationEnd"));
    }

    [Fact]
    public async Task Secret_reads_refused_even_with_session()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);

        var answer = await JsonAsync(await op.Client.SendAsync(Request(HttpMethod.Post, "/test/impersonated-secret-read", t, sessionId.ToString("D"), new { })));
        Assert.Equal("refused", answer.GetString());

        // The same endpoint for the tenant's own user (not impersonating) gets as far as looking the connection up.
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        await GrantAsync(t, user.UserId, rooftop, "crm.configure");
        Assert.Equal("allowed", (await JsonAsync(await user.Client.PostAsJsonAsync("/test/impersonated-secret-read", new { }))).GetString());
    }

    [Fact]
    public async Task Suspended_tenant_can_be_impersonated_and_written()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Suspended", reason = "Unpaid invoice" }), HttpStatusCode.NoContent);

        await ExpectAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/test/pay-types", t)), HttpStatusCode.OK);
        var (sessionId, _) = await StartAsync(op, t);
        await ExpectAsync(await PutSenderNameAsync(op.Client, t, rooftop, "Main Street", sessionId.ToString("D")), HttpStatusCode.NoContent);
        Assert.Equal(1, await SenderNameRowsAsync(t));
    }

    [Fact]
    public async Task Closed_tenant_read_only_no_session()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();
        // A session started while the tenant was open ...
        var (sessionId, _) = await StartAsync(op, t);
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Closed", reason = "Dealer left" }), HttpStatusCode.NoContent);

        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation", new { reason = Reason }), HttpStatusCode.Conflict, TenantClosed);
        await ExpectAsync(await op.Client.SendAsync(Request(HttpMethod.Get, "/test/pay-types", t)), HttpStatusCode.OK);
        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "x", session: null), HttpStatusCode.Forbidden, Forbidden);
        // ... writes nothing once it is closed.
        await ProblemAsync(await PutSenderNameAsync(op.Client, t, rooftop, "x", sessionId.ToString("D")), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(0, await SenderNameRowsAsync(t));
        Assert.Single(await AuditAsync(t, "Ops:ImpersonationStart"));
    }

    [Fact]
    public async Task Start_and_end_are_audited()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();

        // Validation: a reason of 1 to 500 characters; an unknown tenant; the impersonation header on the console route.
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation", new { }), HttpStatusCode.BadRequest);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation", new { reason = "   " }), HttpStatusCode.BadRequest);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation", new { reason = new string('x', 501) }), HttpStatusCode.BadRequest);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{Guid.NewGuid()}/impersonation", new { reason = Reason }), HttpStatusCode.NotFound);
        await ProblemAsync(await op.Client.SendAsync(Request(HttpMethod.Post, $"/ops/tenants/{t}/impersonation", t, body: new { reason = Reason })), HttpStatusCode.Forbidden, Forbidden);
        Assert.Empty(await AuditAsync(t, "Ops:ImpersonationStart"));

        // Non-operators cannot start one.
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/ops/tenants/{t}/impersonation", new { reason = Reason }), HttpStatusCode.Forbidden, Forbidden);

        var (sessionId, expiresAt) = await StartAsync(op, t);
        var start = Assert.Single(await AuditAsync(t, "Ops:ImpersonationStart"));
        Assert.Equal(("Operator", Reason, op.AccountId.ToString("D"), (Guid?)sessionId, (Guid?)null),
            (start.ActorTier, start.Reason, start.OperatorSubject?.ToLowerInvariant(), start.SessionId, start.UserId));
        Assert.Contains(op.AccountId.ToString("D"), start.AfterJson!, StringComparison.OrdinalIgnoreCase);

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
        {
            var row = Assert.Single(await Db.QueryAsync(admin, "SELECT OperatorSubject, Reason, ExpiresAt, EndedAt FROM platform.ImpersonationSession WHERE TenantId = @t AND Id = @s",
                ("@t", t), ("@s", sessionId)));
            Assert.Equal(op.AccountId.ToString("D"), ((string)row[0]!).ToLowerInvariant());
            Assert.Equal(Reason, row[1]);
            Assert.InRange((DateTime)row[2]!, expiresAt.AddSeconds(-1), expiresAt.AddSeconds(1));
            Assert.Null(row[3]);
        }

        await ExpectAsync(await op.Client.DeleteAsync($"/ops/tenants/{t}/impersonation/{sessionId}"), HttpStatusCode.NoContent);
        var end = Assert.Single(await AuditAsync(t, "Ops:ImpersonationEnd"));
        Assert.Equal(("Operator", (Guid?)sessionId), (end.ActorTier, end.SessionId));
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.NotNull(await Db.ScalarAsync(admin, "SELECT EndedAt FROM platform.ImpersonationSession WHERE TenantId = @t AND Id = @s", ("@t", t), ("@s", sessionId)));

        // The reason is audited, never logged.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("Ticket 4417", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Impersonation_session_table_is_tenant_scoped()
    {
        var (t, _) = await TenantAsync();
        var (other, _) = await TenantAsync();
        var op = await OperatorAsync();
        var (sessionId, _) = await StartAsync(op, t);

        // RLS: the other tenant's connection does not see it, on either login.
        foreach (var login in new[] { Sql.AppConnectionString, Sql.PlatformConnectionString })
        {
            await using var connection = await Db.OpenAsync(login, other);
            Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(connection, "SELECT COUNT(*) FROM platform.ImpersonationSession WHERE Id = @s", ("@s", sessionId))));
        }
        await using var own = await Db.OpenAsync(Sql.PlatformConnectionString, t);
        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(own, "SELECT COUNT(*) FROM platform.ImpersonationSession WHERE Id = @s", ("@s", sessionId))));
        // No DELETE: a session is ended, never removed.
        var error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Db.ExecAsync(own, $"DELETE platform.ImpersonationSession WHERE Id = '{sessionId}'"));
        Assert.Equal(229, error.Number);
    }

    private async Task GrantAsync(Guid tenantId, Guid userId, Guid rooftopId, string permission)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "Role " + Guid.NewGuid().ToString("N")[..6] };
        db.Add(role);
        db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = await db.Set<Permission>().Where(p => p.Code == permission).Select(p => p.Id).SingleAsync() });
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = role.Id });
        await db.SaveChangesAsync();
    }
}
