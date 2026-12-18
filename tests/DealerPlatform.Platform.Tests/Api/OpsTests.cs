using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Data.Service;
using DealerPlatform.Data.Web;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>The operator console (<c>/ops</c>), the operator default-deny gate and impersonation (Task 14).</summary>
[Collection("platform")]
public sealed class OpsTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string TenantAccessDenied = "https://dealer-platform/errors/tenant-access-denied";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string ImpersonateHeader = "X-Impersonate-Tenant";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(Guid TenantId, Guid RooftopId)> TenantAsync() =>
        await TestData.SeedTenantAsync(Sql, "Ops " + Guid.NewGuid().ToString("N")[..10]);

    private static Task<Operator> OperatorAsync(IServiceProvider services, Func<HttpClient> newClient, TimeProvider time) =>
        OperatorSignIn.CreateAsync(services, newClient, time);

    private Task<Operator> OperatorAsync() => OperatorAsync(_api.Services, _api.NewClient, _api.Time);

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string? type = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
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

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, Guid? impersonate = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    private static object NewTenantBody(string adminEmail, string plan = "crm-web") => new
    {
        name = "Onboarded " + Guid.NewGuid().ToString("N")[..8],
        planCode = plan,
        rooftopName = "Main Street Motors",
        dealerCode = "MSM-" + Guid.NewGuid().ToString("N")[..6],
        timeZone = "Eastern Standard Time",
        adminEmail,
        adminDisplayName = "Pat Admin",
    };

    private async Task<Guid> CreateTenantAsync(Operator op, string adminEmail, string plan = "crm-web") =>
        (await CreateTenantWithAdminAsync(op, adminEmail, plan)).TenantId;

    /// <summary>Creates a tenant and returns the response's tenant id and the invited administrator's user id.</summary>
    private async Task<(Guid TenantId, Guid AdminUserId)> CreateTenantWithAdminAsync(Operator op, string adminEmail, string plan = "crm-web")
    {
        var created = await JsonAsync(await op.Client.PostAsJsonAsync("/ops/tenants", NewTenantBody(adminEmail, plan)), HttpStatusCode.Created);
        return (created.GetProperty("tenantId").GetGuid(), created.GetProperty("adminUserId").GetGuid());
    }

    /// <summary>Audit rows of <paramref name="tenantId"/> with <paramref name="action"/> (admin connection, as that tenant).</summary>
    private async Task<List<(Guid? UserId, string? AfterJson)>> AuditAsync(Guid tenantId, string action)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin, "SELECT UserId, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = @a ORDER BY At, Id",
            ("@t", tenantId), ("@a", action));
        return rows.Select(r => ((Guid?)r[0], (string?)r[1])).ToList();
    }

    private static async Task<SqlException> SqlErrorAsync(Func<Task> action) => await Assert.ThrowsAsync<SqlException>(action);

    [Fact]
    public async Task Non_operator_gets_403_on_ops()
    {
        var anonymous = _api.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/ops/tenants")).StatusCode);

        var (t, _) = await TenantAsync();
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        await ProblemAsync(await user.Client.GetAsync("/ops/tenants"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await user.Client.GetAsync("/ops/me"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/ops/tenants", NewTenantBody(TestSignIn.NewEmail())), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Suspended", reason = "Ops test" }), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/ops/tenants/{t}/feature-flags", new { module = "Dms", enabled = true }), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{user.UserId}/invite", new { }), HttpStatusCode.Forbidden, Forbidden);

        // Nothing changed.
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal("Active", await Db.ScalarAsync(admin, "SELECT Status FROM platform.Tenant WHERE Id = @t", ("@t", t)));
    }

    [Fact]
    public async Task Create_tenant_provisions_rooftop_roles_admin_and_flags()
    {
        var op = await OperatorAsync();
        var adminEmail = TestSignIn.NewEmail();
        var (t, adminUserId) = await CreateTenantWithAdminAsync(op, adminEmail);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal("Trial", await Db.ScalarAsync(admin, "SELECT Status FROM platform.Tenant WHERE Id = @t", ("@t", t)));

        var rooftops = await Db.QueryAsync(admin, "SELECT Id, Name FROM platform.Rooftop WHERE TenantId = @t", ("@t", t));
        var rooftop = (Guid)Assert.Single(rooftops)[0]!;
        Assert.Equal("Main Street Motors", rooftops[0][1]);

        Assert.Equal("crm-web", await Db.ScalarAsync(admin,
            "SELECT p.Code FROM platform.Subscription s JOIN platform.[Plan] p ON p.Id = s.PlanId WHERE s.TenantId = @t AND s.EndsAt IS NULL", ("@t", t)));

        var flags = (await Db.QueryAsync(admin, "SELECT Module FROM platform.FeatureFlag WHERE TenantId = @t AND IsEnabled = 1 ORDER BY Module", ("@t", t)))
            .Select(r => (string)r[0]!).ToArray();
        Assert.Equal(["Crm", "Websites"], flags);

        Assert.Equal(ReferenceData.RoleTemplates.Count,
            Convert.ToInt32(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.Role WHERE TenantId = @t AND TemplateCode IS NOT NULL", ("@t", t))));

        var users = await Db.QueryAsync(admin, "SELECT Id, Email, DisplayName, Status, IdentityProviderSubject FROM platform.[User] WHERE TenantId = @t", ("@t", t));
        var user = Assert.Single(users);
        var userId = (Guid)user[0]!;
        Assert.Equal(userId, adminUserId); // the response names the invited administrator
        // People data encryption Task 7: stored encrypted only (the plain columns keep their empty defaults); read through the directory.
        Assert.Equal(("", ""), ((string)user[1]!, (string)user[2]!));
        await using (var tenantDb = TenantScope.Create(Sql, t))
            Assert.Equal(new DealerPlatform.Security.People.Person(userId, "Pat Admin", adminEmail, true),
                await TestPeople.Directory(Sql).PersonOfAsync(tenantDb, userId, default));
        Assert.Equal("Invited", user[3]);
        Assert.Null(user[4]);

        Assert.Equal("GroupAdmin", await Db.ScalarAsync(admin,
            "SELECT r.TemplateCode FROM platform.UserRooftopRole ur JOIN platform.Role r ON r.TenantId = ur.TenantId AND r.Id = ur.RoleId " +
            "WHERE ur.TenantId = @t AND ur.UserId = @u AND ur.RooftopId = @r", ("@t", t), ("@u", userId), ("@r", rooftop)));
        Assert.Equal("Eastern Standard Time", await Db.ScalarAsync(admin,
            "SELECT Value FROM platform.TenantSetting WHERE TenantId = @t AND [Key] = N'TimeZone'", ("@t", t)));

        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(admin,
            "SELECT COUNT(*) FROM [identity].Invite WHERE TenantId = @t AND UserId = @u AND UsedAt IS NULL", ("@t", t), ("@u", userId))));
        var email = Assert.Single(_api.Emails.Sent, e => e.To == adminEmail);
        Assert.Equal(AccountEmailKind.Invite, email.Kind);

        var audit = Assert.Single(await AuditAsync(t, "Ops:CreateTenant"));
        Assert.Contains(op.AccountId.ToString("D"), audit.AfterJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(adminEmail, audit.AfterJson!, StringComparison.OrdinalIgnoreCase);

        // The new tenant is in the operator's list.
        var name = (await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{t}"))).GetProperty("name").GetString()!;
        var list = await JsonAsync(await op.Client.GetAsync("/ops/tenants?search=" + Uri.EscapeDataString(name)));
        var listed = list.GetProperty("items").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == t);
        Assert.Equal("Trial", listed.GetProperty("status").GetString());

        // Unknown plan and unknown time zone are validation errors, and create nothing.
        await ProblemAsync(await op.Client.PostAsJsonAsync("/ops/tenants", NewTenantBody(TestSignIn.NewEmail(), "nope")), HttpStatusCode.BadRequest);
        var badZone = await op.Client.PostAsJsonAsync("/ops/tenants", new
        {
            name = "Bad zone", planCode = "crm", rooftopName = "R", dealerCode = "BZ", timeZone = "Mars/Olympus", adminEmail = TestSignIn.NewEmail(), adminDisplayName = "X",
        });
        await ProblemAsync(badZone, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Created_admin_can_accept_invite_and_sign_in()
    {
        var op = await OperatorAsync();
        var adminEmail = TestSignIn.NewEmail();
        var t = await CreateTenantAsync(op, adminEmail, "dms");

        var link = _api.Emails.LastLink(AccountEmailKind.Invite, adminEmail);
        var token = QueryHelpers.ParseQuery(new Uri(link).Query)["token"].ToString();
        Assert.False(string.IsNullOrEmpty(token));

        var client = _api.NewClient();
        await TestSignIn.AcceptInviteAsync(client, token);
        Assert.True((await TestSignIn.LoginAsync(client, adminEmail, TestSignIn.Password)).MfaEnrollmentRequired);
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()));

        var me = await JsonAsync(await client.GetAsync("/api/me"));
        Assert.Equal(t, me.GetProperty("tenantId").GetGuid());
        Assert.Equal(adminEmail, me.GetProperty("email").GetString());
        var rooftop = Assert.Single(me.GetProperty("rooftops").EnumerateArray().ToList());
        Assert.Equal("Main Street Motors", rooftop.GetProperty("name").GetString());
        Assert.Equal(["Group Admin"], rooftop.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());

        // A used invite cannot be re-sent: the user is no longer awaiting one.
        var userId = me.GetProperty("userId").GetGuid();
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{userId}/invite", new { }), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Resend_invite_revokes_the_earlier_link()
    {
        var op = await OperatorAsync();
        var adminEmail = TestSignIn.NewEmail();
        var (t, userId) = await CreateTenantWithAdminAsync(op, adminEmail, "crm");
        var first = _api.Emails.LastLink(AccountEmailKind.Invite, adminEmail);
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{userId}/invite", new { }), HttpStatusCode.NoContent);
        var second = _api.Emails.LastLink(AccountEmailKind.Invite, adminEmail);
        Assert.NotEqual(first, second);
        Assert.Single(await AuditAsync(t, "Ops:ResendInvite"));

        var client = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var old = await client.PostAsJsonAsync("/api/account/invites/accept",
            new { token = QueryHelpers.ParseQuery(new Uri(first).Query)["token"].ToString(), password = TestSignIn.Password });
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        await TestSignIn.AcceptInviteAsync(client, QueryHelpers.ParseQuery(new Uri(second).Query)["token"].ToString());

        // Unknown user in that tenant: 404.
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{Guid.NewGuid()}/invite", new { }), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Resend_invite_emails_only_after_the_invitation_and_its_audit_row_are_committed()
    {
        // User management Task 3 (Task 2 review): the sender looks, on its own connection, at what is committed when it is called.
        InvitationCommitProbe? probe = null;
        await using var api = new ApiFactory(platform) { ConfigureServices = s => s.AddSingleton<IAccountEmailSender>(_ => probe!) };
        probe = new InvitationCommitProbe(Sql, api.Emails);
        var op = await OperatorAsync(api.Services, api.NewClient, api.Time);
        var adminEmail = TestSignIn.NewEmail();
        var created = await JsonAsync(await op.Client.PostAsJsonAsync("/ops/tenants", NewTenantBody(adminEmail, "crm")), HttpStatusCode.Created);
        var (t, userId) = (created.GetProperty("tenantId").GetGuid(), created.GetProperty("adminUserId").GetGuid());

        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{userId}/invite", new { }), HttpStatusCode.NoContent);

        var resent = probe.Seen.Last(o => string.Equals(o.To, adminEmail, StringComparison.OrdinalIgnoreCase));
        Assert.True(resent.InvitationCommitted, "The invitation was emailed before its row was committed.");
        Assert.Contains("Ops:ResendInvite", resent.CommittedActions);
    }

    [Fact]
    public async Task Me_names_the_users_own_dealership_and_staff_get_no_name()
    {
        // Chat plan Task 8: the dealership areas show the dealership's name from /api/me.
        var nameA = "Ops Name A " + Guid.NewGuid().ToString("N")[..8];
        var nameB = "Ops Name B " + Guid.NewGuid().ToString("N")[..8];
        var (a, _) = await TestData.SeedTenantAsync(Sql, nameA);
        var (b, _) = await TestData.SeedTenantAsync(Sql, nameB);
        var userA = await TestSignIn.CreateAsync(Sql, _api.NewClient, a, _api.Time);
        var userB = await TestSignIn.CreateAsync(Sql, _api.NewClient, b, _api.Time);

        var meA = await JsonAsync(await userA.Client.GetAsync("/api/me"));
        Assert.Equal(nameA, meA.GetProperty("tenantName").GetString());
        Assert.DoesNotContain(nameB, meA.GetRawText(), StringComparison.Ordinal);
        var meB = await JsonAsync(await userB.Client.GetAsync("/api/me"));
        Assert.Equal(nameB, meB.GetProperty("tenantName").GetString());
        Assert.DoesNotContain(nameA, meB.GetRawText(), StringComparison.Ordinal);

        // Staff get no dealership name: /api/me refuses an operator, viewing as the dealer or not.
        var op = await OperatorAsync();
        var plain = await op.Client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);
        Assert.DoesNotContain("tenantName", await plain.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var viewing = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        viewing.Headers.Add(ImpersonateHeader, a.ToString("D"));
        var impersonated = await op.Client.SendAsync(viewing);
        Assert.NotEqual(HttpStatusCode.OK, impersonated.StatusCode);
        Assert.DoesNotContain(nameA, await impersonated.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suspend_tenant_blocks_its_users()
    {
        var (t, _) = await TenantAsync();
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode); // tenant status now cached

        var op = await OperatorAsync();
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Suspended", reason = "Ops test" }), HttpStatusCode.NoContent);
        // Immediately: the console invalidated the tenant's cached settings, no TTL wait.
        await ProblemAsync(await user.Client.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);

        var audit = Assert.Single(await AuditAsync(t, "Ops:SetTenantStatus"));
        Assert.Null(audit.UserId);
        Assert.Contains("Suspended", audit.AfterJson, StringComparison.Ordinal);
        Assert.Contains(op.AccountId.ToString("D"), audit.AfterJson, StringComparison.OrdinalIgnoreCase);

        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Active", reason = "Ops test" }), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);

        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Sleeping", reason = "Ops test" }), HttpStatusCode.BadRequest);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{Guid.NewGuid()}/status", new { status = "Suspended", reason = "Ops test" }), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Status_change_succeeds_when_cache_invalidation_fails()
    {
        // Redis down for invalidation only (Task 10: InvalidateAsync throws): the committed change still answers success.
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ITenantSettingsCache>(sp => new FailingInvalidation(ActivatorUtilities.CreateInstance<TenantSettingsCache>(sp)))));
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync(factory.Services, () => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), api.Time);
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/status", new { status = "Suspended", reason = "Ops test" }), HttpStatusCode.NoContent);
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/feature-flags", new { module = "Crm", enabled = true }), HttpStatusCode.NoContent);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal("Suspended", await Db.ScalarAsync(admin, "SELECT Status FROM platform.Tenant WHERE Id = @t", ("@t", t)));
    }

    [Fact]
    public async Task Feature_flag_change_visible_immediately()
    {
        var (t, _) = await TenantAsync();
        var cache = _api.Services.GetRequiredService<ITenantSettingsCache>();
        Assert.Empty((await cache.GetAsync(t, default)).Modules); // cached now

        var op = await OperatorAsync();
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/feature-flags", new { module = "Dms", enabled = true }), HttpStatusCode.NoContent);
        Assert.Equal([ModuleKey.Dms], (await cache.GetAsync(t, default)).Modules);

        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/feature-flags", new { module = "Dms", enabled = false }), HttpStatusCode.NoContent);
        Assert.Empty((await cache.GetAsync(t, default)).Modules);

        var audits = await AuditAsync(t, "Ops:SetFeatureFlag");
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Contains(op.AccountId.ToString("D"), a.AfterJson, StringComparison.OrdinalIgnoreCase));

        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/feature-flags", new { module = "Teleport", enabled = true }), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Verify_site_domain_and_assign_inbound_address()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();

        var hostname = $"w{Guid.NewGuid():N}.example.test";
        Guid domainId;
        await using (var db = TenantScope.Create(Sql, t))
        {
            var site = new Site { TenantId = t, RooftopId = rooftop, Name = "Main", Status = SiteStatus.Draft, ThemeId = ReferenceData.DefaultThemeId, DefaultLocale = "en-US" };
            db.Add(site);
            await db.SaveChangesAsync();
            var domain = new SiteDomain { TenantId = t, SiteId = site.Id, Hostname = hostname };
            db.Add(domain);
            await db.SaveChangesAsync();
            domainId = domain.Id;
        }
        await ExpectAsync(await op.Client.PostAsync($"/ops/tenants/{t}/site-domains/{domainId}/verify", JsonContent.Create(new { })), HttpStatusCode.NoContent);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.NotNull(await Db.ScalarAsync(admin, "SELECT VerifiedAt FROM web.SiteDomain WHERE Id = @d", ("@d", domainId)));
        Assert.Single(await AuditAsync(t, "Ops:VerifySiteDomain"));
        await ProblemAsync(await op.Client.PostAsync($"/ops/tenants/{t}/site-domains/{Guid.NewGuid()}/verify", JsonContent.Create(new { })), HttpStatusCode.NotFound);

        var address = $"leads-{Guid.NewGuid():N}@inbound.example.test";
        var assigned = await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Email", address, purpose = "leads" }), HttpStatusCode.Created);
        var addressId = assigned.GetProperty("id").GetGuid();
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(address, await Db.ScalarAsync(admin, "SELECT Address FROM integration.InboundAddress WHERE Id = @i", ("@i", addressId)));
        Assert.Single(await AuditAsync(t, "Ops:AssignInboundAddress"));

        // Already active anywhere: 409.
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Email", address, purpose = "leads" }), HttpStatusCode.Conflict);
    }

    /// <summary>
    /// Final review M4/M9: a Webhook address (the ADF bearer token) is generated by the server, returned once, and never written to the
    /// audit row in plain text; an Email address stays operator-chosen and audited as given.
    /// </summary>
    [Fact]
    public async Task Webhook_token_is_generated_returned_once_and_redacted_in_the_audit()
    {
        var (t, rooftop) = await TenantAsync();
        var op = await OperatorAsync();

        // A caller-chosen token is refused.
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Webhook", address = Guid.NewGuid().ToString("N"), purpose = "leads" }), HttpStatusCode.BadRequest);

        var first = await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Webhook", purpose = "leads" }), HttpStatusCode.Created);
        var second = await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Webhook", purpose = "leads" }), HttpStatusCode.Created);
        var token = first.GetProperty("token").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", token); // 32 random bytes
        Assert.NotEqual(token, second.GetProperty("token").GetString());
        Assert.True(DealerPlatform.Api.Endpoints.Crm.IntakeEndpoints.IsToken(token));
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(token, await Db.ScalarAsync(admin, "SELECT Address FROM integration.InboundAddress WHERE Id = @i",
                ("@i", first.GetProperty("id").GetGuid())));

        var audits = await AuditAsync(t, "Ops:AssignInboundAddress");
        Assert.Equal(2, audits.Count);
        Assert.DoesNotContain(token, audits[0].AfterJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..16], audits[0].AfterJson!, StringComparison.Ordinal);
        using (var after = JsonDocument.Parse(audits[0].AfterJson!))
            Assert.Matches("^sha256:[0-9a-f]{12}$", after.RootElement.GetProperty("Address").GetString()!);

        // Email addresses are still chosen by the operator, returned without a token and audited as given.
        var address = $"leads-{Guid.NewGuid():N}@inbound.example.test";
        var email = await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Email", address, purpose = "leads" }), HttpStatusCode.Created);
        Assert.False(email.TryGetProperty("token", out var none) && none.ValueKind != JsonValueKind.Null);
        Assert.Contains(address, (await AuditAsync(t, "Ops:AssignInboundAddress"))[2].AfterJson!, StringComparison.Ordinal);
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/inbound-addresses",
            new { rooftopId = rooftop, kind = "Email", purpose = "leads" }), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Impersonated_request_reads_tenant_data_and_is_audited()
    {
        var (t, rooftop) = await TenantAsync();
        var (other, otherRooftop) = await TenantAsync();
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new PayType { TenantId = t, RooftopId = rooftop, Code = "CP", Name = "Customer pay", Category = PayTypeCategory.Customer });
            await db.SaveChangesAsync();
        }
        await using (var db = TenantScope.Create(Sql, other))
        {
            db.Add(new PayType { TenantId = other, RooftopId = otherRooftop, Code = "XX", Name = "Other tenant", Category = PayTypeCategory.Customer });
            await db.SaveChangesAsync();
        }

        var op = await OperatorAsync();
        var codes = await JsonAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/pay-types", t));
        Assert.Equal(["CP"], codes.EnumerateArray().Select(c => c.GetString()!).ToArray());

        var audit = Assert.Single(await AuditAsync(t, "Impersonate"));
        Assert.Null(audit.UserId);
        using (var after = JsonDocument.Parse(audit.AfterJson!))
        {
            Assert.Equal(op.AccountId, after.RootElement.GetProperty("Operator").GetGuid());
            Assert.Equal("/test/pay-types", after.RootElement.GetProperty("Path").GetString());
        }
        Assert.Empty(await AuditAsync(other, "Impersonate"));

        // The impersonated request's context runs on the platform login, not the app login.
        Assert.Equal("dp_platform_test", (await JsonAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/db-user", t))).GetString());

        // Read-only: a write is refused, but the attempt is audited first.
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Post, "/test/pay-types", t, new { }), HttpStatusCode.Forbidden, Forbidden);
        // Permissions beyond support reads are not granted: deal.desk is refused, and the request is still audited.
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Get, $"/test/rooftops/{rooftop}/deals", t), HttpStatusCode.Forbidden, Forbidden);
        // Endpoints about the signed-in tenant user have none to show.
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Get, "/api/me", t), HttpStatusCode.Forbidden, TenantAccessDenied);
        Assert.Equal(5, (await AuditAsync(t, "Impersonate")).Count);

        // Unknown tenant: 404; malformed header: 400 — neither reaches the endpoint. A suspended tenant can be impersonated (Plan 5 Task 6).
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/pay-types", Guid.NewGuid()), HttpStatusCode.NotFound);
        await ExpectAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{other}/status", new { status = "Suspended", reason = "Ops test" }), HttpStatusCode.NoContent);
        Assert.Equal(["XX"], (await JsonAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/pay-types", other))).EnumerateArray().Select(c => c.GetString()!).ToArray());
        using var malformed = new HttpRequestMessage(HttpMethod.Get, "/test/pay-types");
        malformed.Headers.Add(ImpersonateHeader, "not-a-guid");
        await ProblemAsync(await op.Client.SendAsync(malformed), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Operator_without_impersonation_header_gets_403_on_tenant_api()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();

        await ProblemAsync(await op.Client.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await op.Client.GetAsync("/test/customers"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await op.Client.GetAsync("/test/pay-types"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await op.Client.GetAsync("/api/anything-else"), HttpStatusCode.Forbidden, TenantAccessDenied);

        // What an operator may reach: the console, and their own account endpoints.
        Assert.Equal(HttpStatusCode.OK, (await op.Client.GetAsync("/ops/tenants")).StatusCode);
        Assert.Equal(op.AccountId, (await JsonAsync(await op.Client.GetAsync("/ops/me"))).GetProperty("accountId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await op.Client.GetAsync("/api/account/antiforgery")).StatusCode);
        await ExpectAsync(await op.Client.PostAsJsonAsync("/api/account/logout", new { }), HttpStatusCode.NoContent);
        Assert.Empty(await AuditAsync(t, "Impersonate"));
    }

    [Fact]
    public async Task Non_operator_impersonation_header_is_rejected()
    {
        var (t, _) = await TenantAsync();
        var (other, _) = await TenantAsync();
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);

        await ProblemAsync(await SendAsync(user.Client, HttpMethod.Get, "/api/me", other), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await SendAsync(user.Client, HttpMethod.Get, "/api/me", t), HttpStatusCode.Forbidden, Forbidden);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);
        // A tenant user's requests run on the app login.
        await using (var db = TenantScope.Create(Sql, t))
        {
            var role = new DealerPlatform.Data.Platform.Role { TenantId = t, Name = "Reader" };
            db.Add(role);
            db.Add(new RolePermission { TenantId = t, RoleId = role.Id, PermissionId = await db.Set<Permission>().Where(p => p.Code == "customer.read").Select(p => p.Id).SingleAsync() });
            db.Add(new UserRooftopRole { TenantId = t, UserId = user.UserId, RooftopId = await db.Set<Rooftop>().Select(r => r.Id).SingleAsync(), RoleId = role.Id });
            await db.SaveChangesAsync();
        }
        Assert.Equal("dp_app_test", (await JsonAsync(await user.Client.GetAsync("/test/db-user"))).GetString());
        Assert.Empty(await AuditAsync(other, "Impersonate"));

        // Anonymous callers too.
        await ProblemAsync(await SendAsync(_api.NewClient(), HttpMethod.Get, "/api/me", other), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task App_login_cannot_execute_operator_procs()
    {
        var (t, _) = await TenantAsync();
        await using (var none = await Db.OpenAsync(Sql.AppConnectionString))
            Assert.Equal(229, (await SqlErrorAsync(() => CreateTenantProcAsync(none))).Number);

        await using var app = await Db.OpenAsync(Sql.AppConnectionString, t);
        Assert.Equal(229, (await SqlErrorAsync(() => Db.ExecAsync(app, "EXEC platform.usp_SetTenantStatus @Status = N'Suspended', @Reason = N'Ops test'"))).Number);
        Assert.Equal(229, (await SqlErrorAsync(() => Db.ExecAsync(app, "EXEC platform.usp_SetFeatureFlag @Module = N'Dms', @Enabled = 1"))).Number);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal("Active", await Db.ScalarAsync(admin, "SELECT Status FROM platform.Tenant WHERE Id = @t", ("@t", t)));
    }

    [Fact]
    public async Task Create_tenant_refuses_connection_with_tenant_context()
    {
        var (t, _) = await TenantAsync();
        await using var bound = await Db.OpenAsync(Sql.PlatformConnectionString, t);
        Assert.Equal(50060, (await SqlErrorAsync(() => CreateTenantProcAsync(bound))).Number);
    }

    [Fact]
    public async Task Resend_invite_email_failure_returns_502_without_logging_the_address()
    {
        // The sender's exception message names the recipient, as SMTP client errors do.
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAccountEmailSender>(new ThrowingEmailSender())));
        var op = await OperatorAsync(factory.Services, () => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        }), api.Time);
        var adminEmail = TestSignIn.NewEmail();
        var created = await JsonAsync(await op.Client.PostAsJsonAsync("/ops/tenants", NewTenantBody(adminEmail, "crm")), HttpStatusCode.Created);
        Assert.False(created.GetProperty("inviteSent").GetBoolean());
        var t = created.GetProperty("tenantId").GetGuid();
        var userId = created.GetProperty("adminUserId").GetGuid();
        await ProblemAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{t}/users/{userId}/invite", new { }), HttpStatusCode.BadGateway,
            "https://dealer-platform/errors/invite-email-failed");

        // The invite itself committed (the operator can re-send), and nothing in the logs names the recipient.
        Assert.Single(await AuditAsync(t, "Ops:ResendInvite"));
        Assert.DoesNotContain(api.Logs.Entries, e => e.AllText.Contains(adminEmail, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(api.Logs.Entries, e => e.AllText.Contains(nameof(InvalidOperationException), StringComparison.Ordinal) && e.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task Impersonated_write_through_the_request_context_is_refused()
    {
        var (t, rooftop) = await TenantAsync();
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new PayType { TenantId = t, RooftopId = rooftop, Code = "CP", Name = "Customer pay", Category = PayTypeCategory.Customer });
            await db.SaveChangesAsync();
        }
        var op = await OperatorAsync();

        // GET endpoints that write anyway (SaveChanges, and a bulk update that bypasses the change tracker): refused, nothing written.
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/impersonated-write", t), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await SendAsync(op.Client, HttpMethod.Get, "/test/impersonated-bulk-write", t), HttpStatusCode.Forbidden, Forbidden);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
        {
            Assert.Equal(["Customer pay"], (await Db.QueryAsync(admin, "SELECT Name FROM service.PayType WHERE TenantId = @t", ("@t", t))).Select(r => (string)r[0]!).ToArray());
        }
        // The Impersonate audit row (own connection) is still written for each attempt.
        Assert.Equal(2, (await AuditAsync(t, "Impersonate")).Count);

        // The same endpoint for the tenant's own user (app login, not impersonating) writes normally: the guard is impersonation-only.
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        await GrantAsync(t, user.UserId, "customer.read");
        await ExpectAsync(await user.Client.GetAsync("/test/impersonated-write"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Request_context_resolved_before_tenant_resolution_is_refused()
    {
        // A middleware ahead of tenant resolution must not get the request's PlatformDbContext: its login would be chosen too early.
        var response = await _api.NewClient().GetAsync("/test/early-db");
        Assert.Equal("refused", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Operator_gets_403_on_paths_that_only_look_like_the_console()
    {
        var op = await OperatorAsync();
        await ProblemAsync(await op.Client.GetAsync("/opsx/tenants"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await op.Client.GetAsync("/opsx"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await op.Client.GetAsync("/api/accounts-other"), HttpStatusCode.Forbidden, TenantAccessDenied);
    }

    [Fact]
    public async Task Operator_console_path_is_case_insensitive()
    {
        var op = await OperatorAsync();
        await ExpectAsync(await op.Client.GetAsync("/OPS/tenants"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Head_is_allowed_under_impersonation()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();
        await ExpectAsync(await SendAsync(op.Client, HttpMethod.Head, "/test/ping", t), HttpStatusCode.OK);
        var audit = Assert.Single(await AuditAsync(t, "Impersonate"));
        Assert.Contains("HEAD", audit.AfterJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_impersonation_header_values_are_rejected()
    {
        var (t, _) = await TenantAsync();
        var (other, _) = await TenantAsync();
        var op = await OperatorAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/pay-types");
        request.Headers.TryAddWithoutValidation(ImpersonateHeader, [t.ToString(), other.ToString()]);
        await ProblemAsync(await op.Client.SendAsync(request), HttpStatusCode.BadRequest);
        Assert.Empty(await AuditAsync(t, "Impersonate"));
        Assert.Empty(await AuditAsync(other, "Impersonate"));
    }

    [Fact]
    public async Task Impersonation_header_on_ops_is_ignored_and_not_audited()
    {
        var (t, _) = await TenantAsync();
        var op = await OperatorAsync();
        var tenants = await JsonAsync(await SendAsync(op.Client, HttpMethod.Get, "/ops/tenants", t));
        Assert.True(tenants.GetProperty("total").GetInt32() > 1); // the cross-tenant list, not a view as tenant t
        await ExpectAsync(await SendAsync(op.Client, HttpMethod.Get, "/ops/me", t), HttpStatusCode.OK);
        Assert.Empty(await AuditAsync(t, "Impersonate"));
    }

    private async Task GrantAsync(Guid tenantId, Guid userId, string permission)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new DealerPlatform.Data.Platform.Role { TenantId = tenantId, Name = "Role " + Guid.NewGuid().ToString("N")[..6] };
        db.Add(role);
        db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = await db.Set<Permission>().Where(p => p.Code == permission).Select(p => p.Id).SingleAsync() });
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = await db.Set<Rooftop>().Select(r => r.Id).SingleAsync(), RoleId = role.Id });
        await db.SaveChangesAsync();
    }

    /// <summary>An email sender whose failure message names the recipient (as SMTP client exceptions do).</summary>
    private sealed class ThrowingEmailSender : IAccountEmailSender
    {
        public Task SendAsync(AccountEmail email, CancellationToken ct) =>
            throw new InvalidOperationException($"Mailbox unavailable: {email.To}");
    }

    private static async Task CreateTenantProcAsync(SqlConnection connection)
    {
        // Hand-built on purpose: the procedure itself, not the endpoint (people data encryption Task 7: the successor; its predecessor
        // usp_CreateTenant refuses every call). Made-up ciphertext: these checks never get as far as storing it.
        await using var cmd = new SqlCommand("platform.usp_CreateTenantV2", connection) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@TenantId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@AdminUserId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@Name", "Proc " + Guid.NewGuid().ToString("N")[..8]);
        cmd.Parameters.AddWithValue("@PlanCode", "crm");
        cmd.Parameters.AddWithValue("@RooftopName", "Main");
        cmd.Parameters.AddWithValue("@DealerCode", "P1");
        cmd.Parameters.AddWithValue("@TimeZone", "UTC");
        cmd.Parameters.Add(new SqlParameter("@AdminEmailEncrypted", SqlDbType.VarBinary, -1) { Value = new byte[40] });
        cmd.Parameters.Add(new SqlParameter("@AdminDisplayNameEncrypted", SqlDbType.VarBinary, -1) { Value = new byte[30] });
        cmd.Parameters.AddWithValue("@AdminEncryptionKeyId", "dek-test");
        cmd.Parameters.Add(new SqlParameter("@AdminEmailFingerprint", SqlDbType.Binary, 32) { Value = new byte[32] });
        cmd.Parameters.Add(new SqlParameter("@InviteToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output });
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>The real settings cache, except that invalidation fails as it does when Redis is unreachable.</summary>
    private sealed class FailingInvalidation(ITenantSettingsCache inner) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) => inner.GetAsync(tenantId, ct);

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) =>
            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "test: Redis unreachable");
    }
}
