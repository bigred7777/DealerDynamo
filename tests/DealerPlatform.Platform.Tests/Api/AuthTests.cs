using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Identity;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Api;

[Collection("platform")]
public sealed class AuthTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string MfaEnrollmentRequired = "https://dealer-platform/errors/mfa-enrollment-required";
    private const string TenantAccessDenied = "https://dealer-platform/errors/tenant-access-denied";
    private const string WrongPassword = "Wrong-Password-1!";
    private static readonly TimeSpan PastRevalidation = TimeSpan.FromSeconds(61);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(Guid TenantId, Guid RooftopId)> TenantAsync() =>
        await TestData.SeedTenantAsync(Sql, "Api " + Guid.NewGuid().ToString("N")[..10]);

    private Task<SignedInUser> SignInAsync(Guid tenantId, string displayName = "Test User") =>
        TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: displayName);

    /// <summary>An accepted invite (account exists, no authenticator yet) and a client that has not signed in.</summary>
    private async Task<(HttpClient Client, Guid UserId, string Email)> AcceptedAccountAsync(Guid tenantId)
    {
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, tenantId);
        var client = _api.NewClient();
        await TestSignIn.AcceptInviteAsync(client, await TestSignIn.InviteAsync(Sql, tenantId, userId));
        return (client, userId, email);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object? body = null) =>
        client.PostAsJsonAsync(path, body ?? new { });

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

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<IdentityAccount> AccountAsync(string email)
    {
        await using var scope = _api.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByEmailAsync(email))!;
    }

    private async Task AssignRoleAsync(Guid tenantId, Guid userId, Guid rooftopId, string roleName)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = roleName };
        db.Add(role);
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = role.Id });
        await db.SaveChangesAsync();
    }

    /// <summary>Gives the user a new role at the rooftop holding exactly <paramref name="codes"/>.</summary>
    private async Task GrantRoleAsync(Guid tenantId, Guid userId, Guid rooftopId, string roleName, IReadOnlyCollection<string> codes)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = roleName };
        db.Add(role);
        foreach (var permissionId in await db.Set<Permission>().Where(p => codes.Contains(p.Code)).Select(p => p.Id).ToListAsync())
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = role.Id });
        await db.SaveChangesAsync();
    }

    /// <summary>A second store of the dealership.</summary>
    private async Task<Guid> AddRooftopAsync(Guid tenantId, string name)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var rooftop = new Rooftop { Id = Guid.NewGuid(), TenantId = tenantId, Name = name, DealerCode = "D-" + Guid.NewGuid().ToString("N")[..8] };
        db.Add(rooftop);
        await db.SaveChangesAsync();
        return rooftop.Id;
    }

    /// <summary>
    /// Writes a setting of the dealership (no rooftop) or of one store. Written before the user's first request: the API caches the dealership's
    /// settings from then on.
    /// </summary>
    private async Task SetSettingAsync(Guid tenantId, Guid? rooftopId, string key, string value)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new TenantSetting { TenantId = tenantId, RooftopId = rooftopId, Key = key, Value = value });
        await db.SaveChangesAsync();
    }

    private static string[] Codes(JsonElement store, string property) =>
        [.. store.GetProperty(property).EnumerateArray().Select(c => c.GetString()!)];

    /// <summary>A six-digit code that is not valid in any of the accepted time steps around now.</summary>
    private string WrongCode(string key)
    {
        var now = _api.Time.GetUtcNow();
        var valid = Enumerable.Range(-3, 7).Select(i => Totp.Code(key, now.AddSeconds(30 * i))).ToHashSet();
        var code = 123456;
        while (valid.Contains(code.ToString("D6"))) code++;
        return code.ToString("D6");
    }

    [Fact]
    public async Task Me_returns_tenant_user_and_rooftops()
    {
        var (t, rooftop) = await TenantAsync();
        var user = await SignInAsync(t, "Pat Seller");
        await AssignRoleAsync(t, user.UserId, rooftop, "Sales");
        await AssignRoleAsync(t, user.UserId, rooftop, "Desk");

        var me = await JsonAsync(await user.Client.GetAsync("/api/me"));
        Assert.Equal(t, me.GetProperty("tenantId").GetGuid());
        Assert.Equal(user.UserId, me.GetProperty("userId").GetGuid());
        Assert.Equal(user.Email, me.GetProperty("email").GetString());
        Assert.Equal("Pat Seller", me.GetProperty("displayName").GetString());
        var store = Assert.Single(me.GetProperty("rooftops").EnumerateArray());
        Assert.Equal(rooftop, store.GetProperty("rooftopId").GetGuid());
        Assert.EndsWith(" Main", store.GetProperty("name").GetString());
        Assert.Equal(new[] { "Desk", "Sales" }, store.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
    }

    [Fact]
    public async Task Me_lists_each_store_permissions_and_time_zone()
    {
        var (t, storeA) = await TenantAsync();
        var storeB = await AddRooftopAsync(t, "Example West Store");
        await SetSettingAsync(t, null, SettingKeys.TimeZone, "Eastern Standard Time");
        await SetSettingAsync(t, storeB, SettingKeys.TimeZone, "Pacific Standard Time");
        var user = await SignInAsync(t, "Jordan Sample");
        var salesperson = ReferenceData.RoleTemplates.Single(r => r.Code == "Salesperson").Permissions;
        var manager = ReferenceData.RoleTemplates.Single(r => r.Code == "SalesManager").Permissions;
        await GrantRoleAsync(t, user.UserId, storeA, "Salesperson", salesperson);
        await GrantRoleAsync(t, user.UserId, storeB, "Sales Manager", manager);
        // Task 2 review m1: another person of the dealership is a Sales Manager at store A; the signed-in person's codes there stay theirs.
        var colleague = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Casey Placeholder");
        await GrantRoleAsync(t, colleague, storeA, "Sales Manager at A", manager);

        var stores = (await JsonAsync(await user.Client.GetAsync("/api/me"))).GetProperty("rooftops").EnumerateArray()
            .ToDictionary(s => s.GetProperty("rooftopId").GetGuid());
        var a = stores[storeA];
        Assert.Equal(salesperson.Order(StringComparer.Ordinal), Codes(a, "permissions"));
        Assert.DoesNotContain("lead.assign", Codes(a, "permissions"));
        Assert.Equal("America/New_York", a.GetProperty("timeZone").GetString());
        var b = stores[storeB];
        Assert.Equal(manager.Distinct().Order(StringComparer.Ordinal), Codes(b, "permissions"));
        Assert.Contains("lead.assign", Codes(b, "permissions"));
        Assert.Contains("report.read", Codes(b, "permissions"));
        Assert.Equal("America/Los_Angeles", b.GetProperty("timeZone").GetString());
        Assert.Equal(["Sales Manager"], Codes(b, "roles"));
    }

    [Fact]
    public async Task Me_answers_an_empty_time_zone_when_the_setting_is_missing()
    {
        var (t, storeA) = await TenantAsync();
        var storeB = await AddRooftopAsync(t, "Example North Store");
        // The catalog refuses such a value; written directly, it stands for any id the server cannot convert.
        await SetSettingAsync(t, storeB, SettingKeys.TimeZone, "Mars Standard Time");
        var user = await SignInAsync(t);
        await AssignRoleAsync(t, user.UserId, storeA, "Sales");
        await AssignRoleAsync(t, user.UserId, storeB, "Desk");

        var stores = (await JsonAsync(await user.Client.GetAsync("/api/me"))).GetProperty("rooftops").EnumerateArray()
            .ToDictionary(s => s.GetProperty("rooftopId").GetGuid());
        Assert.Equal("", stores[storeA].GetProperty("timeZone").GetString());
        Assert.Equal("", stores[storeB].GetProperty("timeZone").GetString());
        // Roles that grant nothing: no permission codes.
        Assert.Empty(Codes(stores[storeA], "permissions"));
        Assert.Empty(Codes(stores[storeB], "permissions"));
    }

    /// <summary>
    /// Task 2 review m2: a store's own value wins even when the server cannot convert it, so a store with an unknown zone answers "" although
    /// the dealership's zone is valid (no fall-back for an unknown value; the dealership's zone applies only to a store with no value).
    /// </summary>
    [Fact]
    public async Task Me_answers_an_empty_time_zone_for_a_store_whose_own_value_is_unknown()
    {
        var (t, storeA) = await TenantAsync();
        var storeB = await AddRooftopAsync(t, "Example North Store");
        await SetSettingAsync(t, null, SettingKeys.TimeZone, "Eastern Standard Time");
        await SetSettingAsync(t, storeB, SettingKeys.TimeZone, "Mars Standard Time");
        var user = await SignInAsync(t);
        await AssignRoleAsync(t, user.UserId, storeA, "Sales");
        await AssignRoleAsync(t, user.UserId, storeB, "Desk");

        var stores = (await JsonAsync(await user.Client.GetAsync("/api/me"))).GetProperty("rooftops").EnumerateArray()
            .ToDictionary(s => s.GetProperty("rooftopId").GetGuid());
        Assert.Equal("America/New_York", stores[storeA].GetProperty("timeZone").GetString());
        Assert.Equal("", stores[storeB].GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task Anonymous_is_401()
    {
        var client = _api.NewClient();
        var response = await client.GetAsync("/api/me");
        await ProblemAsync(response, HttpStatusCode.Unauthorized, ProblemTypes.Unauthenticated);
        Assert.Null(response.Headers.Location);

        // A state change without a session is refused too, with or without an antiforgery token.
        await ProblemAsync(await PostAsync(client, "/api/account/authenticator/verify", new { code = "123456" }), HttpStatusCode.Unauthorized, ProblemTypes.Unauthenticated);
        await TestSignIn.RefreshAntiforgeryAsync(client);
        await ProblemAsync(await PostAsync(client, "/api/account/authenticator/verify", new { code = "123456" }), HttpStatusCode.Unauthorized, ProblemTypes.Unauthenticated);
    }

    [Fact]
    public async Task Sign_in_cookie_is_host_prefixed_secure_strict_and_http_only()
    {
        var (t, _) = await TenantAsync();
        var (client, _, email) = await AcceptedAccountAsync(t);
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var response = await PostAsync(client, "/api/account/login", new { email, password = TestSignIn.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-dp=", StringComparison.Ordinal));
        var attributes = cookie.Split(';').Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("secure", attributes);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);
        Assert.DoesNotContain(attributes, a => a.StartsWith("domain=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Wrong_password_is_401_and_counts_toward_lockout()
    {
        var (t, _) = await TenantAsync();
        var (client, _, email) = await AcceptedAccountAsync(t);
        await TestSignIn.RefreshAntiforgeryAsync(client);

        var wrong = await ProblemAsync(await PostAsync(client, "/api/account/login", new { email, password = WrongPassword }), HttpStatusCode.Unauthorized, ProblemTypes.InvalidCredentials);
        Assert.Equal(1, (await AccountAsync(email)).AccessFailedCount);

        // An unknown address gets the very same answer (no account enumeration).
        var unknown = await ProblemAsync(await PostAsync(client, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword }), HttpStatusCode.Unauthorized);
        Assert.Equal(wrong.GetProperty("type").GetString(), unknown.GetProperty("type").GetString());
        Assert.Equal(wrong.GetProperty("title").GetString(), unknown.GetProperty("title").GetString());
        Assert.Equal(wrong.GetProperty("detail").GetString(), unknown.GetProperty("detail").GetString());

        // Neither left a session behind.
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Locked_account_returns_423()
    {
        var (t, _) = await TenantAsync();
        var (client, _, email) = await AcceptedAccountAsync(t);
        await TestSignIn.RefreshAntiforgeryAsync(client);

        for (var i = 1; i < PasswordPolicy.MaxFailedAttempts; i++)
            await ProblemAsync(await PostAsync(client, "/api/account/login", new { email, password = WrongPassword }), HttpStatusCode.Unauthorized);
        await ProblemAsync(await PostAsync(client, "/api/account/login", new { email, password = WrongPassword }), (HttpStatusCode)423, ProblemTypes.AccountLocked);

        // The right password does not get through a lockout.
        await ProblemAsync(await PostAsync(client, "/api/account/login", new { email, password = TestSignIn.Password }), (HttpStatusCode)423, ProblemTypes.AccountLocked);
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Password_alone_does_not_grant_access_when_authenticator_enrolled()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var client = _api.NewClient();

        var login = await TestSignIn.LoginAsync(client, user.Email, user.Password);
        Assert.True(login.RequiresTwoFactor);
        Assert.False(login.MfaEnrollmentRequired);

        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
        await ProblemAsync(await client.GetAsync("/api/account/authenticator"), HttpStatusCode.Unauthorized);
        await ProblemAsync(await PostAsync(client, "/api/account/authenticator/verify", new { code = Totp.Code(user.AuthenticatorKey, _api.Time.GetUtcNow()) }), HttpStatusCode.Unauthorized);

        // "Remember this machine" is never honoured: the second factor is required on every sign-in.
        await ProblemAsync(await PostAsync(client, "/api/account/login/2fa", new { code = Totp.Code(user.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(60)), rememberMachine = true }), HttpStatusCode.BadRequest, ProblemTypes.ValidationFailed);
    }

    [Fact]
    public async Task Account_without_authenticator_is_restricted_to_enrollment()
    {
        var (t, _) = await TenantAsync();
        var (client, _, email) = await AcceptedAccountAsync(t);

        var login = await TestSignIn.LoginAsync(client, email, TestSignIn.Password);
        Assert.False(login.RequiresTwoFactor);
        Assert.True(login.MfaEnrollmentRequired);

        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Forbidden, MfaEnrollmentRequired);

        var authenticator = await JsonAsync(await client.GetAsync("/api/account/authenticator"));
        var key = authenticator.GetProperty("sharedKey").GetString()!;
        Assert.Matches("^[A-Z2-7]{32}$", key);
        var uri = authenticator.GetProperty("authenticatorUri").GetString()!;
        Assert.StartsWith("otpauth://totp/", uri);
        Assert.Contains("secret=" + key, uri);
        Assert.Contains("issuer=", uri);

        // The key is stable while enrolling (asking again does not invalidate what the user scanned).
        Assert.Equal(key, await TestSignIn.GetAuthenticatorKeyAsync(client));

        // A wrong code does not enroll.
        await ProblemAsync(await PostAsync(client, "/api/account/authenticator/verify", new { code = WrongCode(key) }), HttpStatusCode.BadRequest, ProblemTypes.InvalidCode);
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Forbidden, MfaEnrollmentRequired);

        // Still restricted after the security stamp revalidates (the session survives its own key creation).
        _api.Time.Advance(PastRevalidation);
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Forbidden, MfaEnrollmentRequired);

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, "/api/account/logout")).StatusCode);
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Enrollment_then_2fa_sign_in_works_and_recovery_codes_work_once()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t); // enrolls, signs out, signs in with password + TOTP
        Assert.Equal(10, user.RecoveryCodes.Count);
        Assert.Equal(10, user.RecoveryCodes.Distinct().Count());
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);

        // Enrollment is over: the key is not shown again and codes are not reissued.
        await ProblemAsync(await user.Client.GetAsync("/api/account/authenticator"), HttpStatusCode.Conflict, ProblemTypes.MfaAlreadyEnrolled);
        await ProblemAsync(await PostAsync(user.Client, "/api/account/authenticator/verify", new { code = Totp.Code(user.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(60)) }), HttpStatusCode.Conflict, ProblemTypes.MfaAlreadyEnrolled);

        // A TOTP code is good for one sign-in only. Real time keeps flowing under the host's clock, so "the same code" must be one
        // string computed once: recomputing it later could land in the next 30 s step (a different, still-valid code) when a step
        // boundary falls between the two computations. First move the host clock past every step the sign-in above spent, so the
        // code is guaranteed fresh whatever the wall-clock phase.
        _api.Time.Advance(PastRevalidation);
        var spent = Totp.Code(user.AuthenticatorKey, _api.Time.GetUtcNow());
        var firstUse = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(firstUse, user.Email, user.Password)).RequiresTwoFactor);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(firstUse, "/api/account/login/2fa", new { code = spent, rememberMachine = false })).StatusCode);
        var replay = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(replay, user.Email, user.Password)).RequiresTwoFactor);
        await ProblemAsync(await PostAsync(replay, "/api/account/login/2fa", new { code = spent, rememberMachine = false }), HttpStatusCode.Unauthorized, ProblemTypes.InvalidCode);

        var second = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(second, user.Email, user.Password)).RequiresTwoFactor);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(second, "/api/account/login/recovery", new { code = user.RecoveryCodes[0] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/api/me")).StatusCode);

        var third = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(third, user.Email, user.Password)).RequiresTwoFactor);
        await ProblemAsync(await PostAsync(third, "/api/account/login/recovery", new { code = user.RecoveryCodes[0] }), HttpStatusCode.Unauthorized, ProblemTypes.InvalidCode);
        await ProblemAsync(await third.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(third, "/api/account/login/recovery", new { code = user.RecoveryCodes[1] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await third.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Two_factor_failures_lock_the_account_and_recovery_codes_respect_the_lockout()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var attacker = _api.NewClient();
        var wrong = WrongCode(user.AuthenticatorKey);

        Assert.True((await TestSignIn.LoginAsync(attacker, user.Email, user.Password)).RequiresTwoFactor);
        for (var i = 0; i < 3; i++)
            await ProblemAsync(await PostAsync(attacker, "/api/account/login/2fa", new { code = wrong, rememberMachine = false }), HttpStatusCode.Unauthorized, ProblemTypes.InvalidCode);

        // Signing in with the password again does not reset the second-factor failure count.
        Assert.True((await TestSignIn.LoginAsync(attacker, user.Email, user.Password)).RequiresTwoFactor);
        await ProblemAsync(await PostAsync(attacker, "/api/account/login/recovery", new { code = "0000-0000" }), HttpStatusCode.Unauthorized, ProblemTypes.InvalidCode);
        await ProblemAsync(await PostAsync(attacker, "/api/account/login/2fa", new { code = wrong, rememberMachine = false }), (HttpStatusCode)423, ProblemTypes.AccountLocked);

        // Locked: neither a valid TOTP code nor a valid recovery code gets in.
        await ProblemAsync(await PostAsync(attacker, "/api/account/login/2fa", new { code = Totp.Code(user.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(60)), rememberMachine = false }), (HttpStatusCode)423, ProblemTypes.AccountLocked);
        await ProblemAsync(await PostAsync(attacker, "/api/account/login/recovery", new { code = user.RecoveryCodes[0] }), (HttpStatusCode)423, ProblemTypes.AccountLocked);
        await ProblemAsync(await attacker.GetAsync("/api/me"), HttpStatusCode.Unauthorized);
        Assert.True((await AccountAsync(user.Email)).LockoutEnd > DateTimeOffset.UtcNow);
    }

    /// <summary>A host whose per-IP failure ceiling is <paramref name="ipFailures"/> (every test client shares one remote address).</summary>
    private static WebApplicationFactory<ApiEntryPoint> LimitedFactory(ApiFactory api, int ipFailures, int perAccount = 10) =>
        api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Account:RateLimit:PerIpFailureLimit", ipFailures.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Account:RateLimit:PerAccountLimit", perAccount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

    private static HttpClient NewClient(WebApplicationFactory<ApiEntryPoint> factory) => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    [Fact]
    public async Task Successful_sign_ins_from_one_ip_are_not_limited()
    {
        // Ruling R17: a store's staff share one public IP; only failures count against the per-IP ceiling.
        await using var api = new ApiFactory(platform);
        var factory = LimitedFactory(api, ipFailures: 3, perAccount: 100);
        var (t, _) = await TenantAsync();
        var user = await TestSignIn.CreateAsync(Sql, () => NewClient(factory), t, api.Time);

        var client = NewClient(factory);
        await TestSignIn.RefreshAntiforgeryAsync(client);
        // Two failures stay under the ceiling of three...
        for (var i = 0; i < 2; i++)
            await ProblemAsync(await PostAsync(client, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword }), HttpStatusCode.Unauthorized);
        // ...and far more successful password steps than the ceiling are never refused.
        for (var i = 0; i < 12; i++)
        {
            var signedIn = NewClient(factory);
            Assert.True((await TestSignIn.LoginAsync(signedIn, user.Email, user.Password)).RequiresTwoFactor);
        }
    }

    [Fact]
    public async Task Failures_from_one_ip_past_the_ceiling_are_limited()
    {
        await using var api = new ApiFactory(platform);
        var factory = LimitedFactory(api, ipFailures: 3);
        var (t, _) = await TenantAsync();
        var user = await TestSignIn.CreateAsync(Sql, () => NewClient(factory), t, api.Time);

        var client = NewClient(factory);
        await TestSignIn.RefreshAntiforgeryAsync(client);
        // Different addresses, so the per-account bucket never fills: only the per-IP failure count can refuse.
        for (var i = 0; i < 3; i++)
            await ProblemAsync(await PostAsync(client, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword }), HttpStatusCode.Unauthorized);

        var limited = await PostAsync(client, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword });
        await ProblemAsync(limited, HttpStatusCode.TooManyRequests, ProblemTypes.RateLimited);
        Assert.NotNull(limited.Headers.RetryAfter);
        // While the IP is over its ceiling even correct credentials wait (the bucket cannot tell an attacker from staff).
        var staff = NewClient(factory);
        await TestSignIn.RefreshAntiforgeryAsync(staff);
        await ProblemAsync(await PostAsync(staff, "/api/account/login", new { email = user.Email, password = user.Password }), HttpStatusCode.TooManyRequests, ProblemTypes.RateLimited);
        // Another action's failure bucket is separate.
        await ProblemAsync(await PostAsync(client, "/api/account/password/reset", new { email = TestSignIn.NewEmail(), token = "bm9wZQ", newPassword = "Xx-123456789!" }),
            HttpStatusCode.BadRequest, ProblemTypes.InvalidToken);
    }

    [Fact]
    public async Task Login_is_rate_limited_per_email()
    {
        var client = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var email = TestSignIn.NewEmail();
        for (var i = 0; i < 10; i++)
            await ProblemAsync(await PostAsync(client, "/api/account/login", new { email, password = WrongPassword }), HttpStatusCode.Unauthorized);

        var limited = await PostAsync(client, "/api/account/login", new { email = email.ToUpperInvariant(), password = WrongPassword });
        await ProblemAsync(limited, HttpStatusCode.TooManyRequests, ProblemTypes.RateLimited);
        Assert.NotNull(limited.Headers.RetryAfter);

        // Another address is not affected.
        await ProblemAsync(await PostAsync(client, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword }), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Forgot_password_never_reveals_account_existence()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var client = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var unknownEmail = TestSignIn.NewEmail();

        var known = await PostAsync(client, "/api/account/password/forgot", new { email = user.Email });
        var unknown = await PostAsync(client, "/api/account/password/forgot", new { email = unknownEmail });
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(known.Content.Headers.ContentType?.MediaType, unknown.Content.Headers.ContentType?.MediaType);

        // Sent from the background queue (user management Task 1, fix round 1): wait for it, then check it was the only one.
        await _api.Emails.WaitForAsync(AccountEmailKind.PasswordReset, user.Email);
        Assert.Single(_api.Emails.Sent, e => e.Kind == AccountEmailKind.PasswordReset && e.To == user.Email);
        Assert.DoesNotContain(_api.Emails.Sent, e => e.To == unknownEmail);

        // Resetting an unknown address fails exactly like a bad token for a known one.
        var badToken = await ProblemAsync(await PostAsync(client, "/api/account/password/reset", new { email = user.Email, token = "AAAA", newPassword = "New-Password-42!" }), HttpStatusCode.BadRequest, ProblemTypes.InvalidToken);
        var noAccount = await ProblemAsync(await PostAsync(client, "/api/account/password/reset", new { email = unknownEmail, token = "AAAA", newPassword = "New-Password-42!" }), HttpStatusCode.BadRequest, ProblemTypes.InvalidToken);
        Assert.Equal(badToken.GetProperty("detail").GetString(), noAccount.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Password_reset_invalidates_existing_cookies()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);

        var anonymous = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(anonymous);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(anonymous, "/api/account/password/forgot", new { email = user.Email })).StatusCode);
        var link = new Uri((await _api.Emails.WaitForAsync(AccountEmailKind.PasswordReset, user.Email)).Link!);
        var query = QueryHelpers.ParseQuery(link.Query);
        const string newPassword = "Brand-New-Password-7";
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(anonymous, "/api/account/password/reset",
            new { email = user.Email, token = query["token"].ToString(), newPassword })).StatusCode);

        // The old session dies at the next security-stamp check (at most 60 s), not at cookie expiry.
        _api.Time.Advance(PastRevalidation);
        await ProblemAsync(await user.Client.GetAsync("/api/me"), HttpStatusCode.Unauthorized);

        // The token is single use, the old password is gone, the new one (plus TOTP) works.
        await ProblemAsync(await PostAsync(anonymous, "/api/account/password/reset",
            new { email = user.Email, token = query["token"].ToString(), newPassword = "Another-Password-8" }), HttpStatusCode.BadRequest, ProblemTypes.InvalidToken);
        var fresh = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(fresh);
        await ProblemAsync(await PostAsync(fresh, "/api/account/login", new { email = user.Email, password = user.Password }), HttpStatusCode.Unauthorized);
        await TestSignIn.SignInWithTotpAsync(fresh, user.Email, newPassword, user.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(30));
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Disabled_user_is_refused_within_60_seconds()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode); // status now cached

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.[User] SET Status = N'Disabled' WHERE Id = @u", ("@u", user.UserId)));

        _api.Time.Advance(PastRevalidation);
        await ProblemAsync(await user.Client.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);
        await ProblemAsync(await user.Client.GetAsync("/api/account/authenticator"), HttpStatusCode.Forbidden, TenantAccessDenied);

        // A new sign-in gets no further.
        var fresh = _api.NewClient();
        await TestSignIn.SignInWithTotpAsync(fresh, user.Email, user.Password, user.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(30));
        await ProblemAsync(await fresh.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);
    }

    [Fact]
    public async Task Suspended_tenant_is_refused()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.Tenant SET Status = N'Suspended' WHERE Id = @t", ("@t", t)));
        // What the operator console does after changing the status (Task 14); without it, staleness is bounded at 60 s by the cache TTLs.
        await _api.Services.GetRequiredService<ITenantSettingsCache>().InvalidateAsync(t, default);

        await ProblemAsync(await user.Client.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);
    }

    [Fact]
    public async Task State_change_without_antiforgery_is_rejected()
    {
        var anonymous = _api.NewClient();
        await ProblemAsync(await PostAsync(anonymous, "/api/account/login", new { email = TestSignIn.NewEmail(), password = WrongPassword }), HttpStatusCode.BadRequest, ProblemTypes.AntiforgeryInvalid);
        await ProblemAsync(await PostAsync(anonymous, "/api/account/password/forgot", new { email = TestSignIn.NewEmail() }), HttpStatusCode.BadRequest, ProblemTypes.AntiforgeryInvalid);

        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var token = user.Client.DefaultRequestHeaders.GetValues(TestSignIn.AntiforgeryHeader).Single();

        user.Client.DefaultRequestHeaders.Remove(TestSignIn.AntiforgeryHeader);
        await ProblemAsync(await PostAsync(user.Client, "/api/account/logout"), HttpStatusCode.BadRequest, ProblemTypes.AntiforgeryInvalid);

        user.Client.DefaultRequestHeaders.Add(TestSignIn.AntiforgeryHeader, "not-a-token");
        await ProblemAsync(await PostAsync(user.Client, "/api/account/logout"), HttpStatusCode.BadRequest, ProblemTypes.AntiforgeryInvalid);

        // A token issued to an anonymous visitor is not valid for the signed-in user.
        await TestSignIn.RefreshAntiforgeryAsync(anonymous);
        user.Client.DefaultRequestHeaders.Remove(TestSignIn.AntiforgeryHeader);
        user.Client.DefaultRequestHeaders.Add(TestSignIn.AntiforgeryHeader, anonymous.DefaultRequestHeaders.GetValues(TestSignIn.AntiforgeryHeader).Single());
        await ProblemAsync(await PostAsync(user.Client, "/api/account/logout"), HttpStatusCode.BadRequest, ProblemTypes.AntiforgeryInvalid);

        // Nothing changed: the session is intact, and the right token works.
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/api/me")).StatusCode);
        user.Client.DefaultRequestHeaders.Remove(TestSignIn.AntiforgeryHeader);
        user.Client.DefaultRequestHeaders.Add(TestSignIn.AntiforgeryHeader, token);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(user.Client, "/api/account/logout")).StatusCode);
    }

    [Fact]
    public async Task Correlation_id_is_echoed_and_generated()
    {
        var client = _api.NewClient();
        var supplied = Guid.NewGuid().ToString();
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/health/live"))
        {
            request.Headers.Add(CorrelationMiddleware.HeaderName, supplied);
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(supplied, response.Headers.GetValues(CorrelationMiddleware.HeaderName).Single());
        }

        var generated = await client.GetAsync("/health/live");
        Assert.True(Guid.TryParse(generated.Headers.GetValues(CorrelationMiddleware.HeaderName).Single(), out var id) && id != Guid.Empty);

        // Garbage is not echoed (header injection, log forging): a fresh id replaces it.
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/me"))
        {
            request.Headers.TryAddWithoutValidation(CorrelationMiddleware.HeaderName, "abc\"; DROP");
            var response = await client.SendAsync(request);
            var echoed = response.Headers.GetValues(CorrelationMiddleware.HeaderName).Single();
            Assert.True(Guid.TryParse(echoed, out _));
            var problem = await ProblemAsync(response, HttpStatusCode.Unauthorized);
            Assert.Equal(echoed, problem.GetProperty("correlationId").GetString());
        }
    }

    [Fact]
    public async Task Ready_health_reports_all_dependencies()
    {
        var response = await _api.NewClient().GetAsync("/health/ready");
        var body = await JsonAsync(response);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        var checks = body.GetProperty("checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
        // Ruling R18: the three SQL logins and Redis; no RabbitMQ (the API never publishes: Workers owns the broker).
        Assert.Equal(new Dictionary<string, string?>
        {
            ["sql-app"] = "Healthy", ["sql-identity"] = "Healthy", ["sql-platform"] = "Healthy", ["redis"] = "Healthy",
            ["schema"] = "Healthy", // every migration of this build is applied (SchemaStartupCheck)
        }, checks);
        Assert.Null(_api.Services.GetService<DealerPlatform.Messaging.RabbitMqConnection>());

        Assert.Equal(HttpStatusCode.OK, (await _api.NewClient().GetAsync("/health/live")).StatusCode);
    }

    private static async Task<Dictionary<string, string?>> ReadyChecksAsync(HttpResponseMessage response, HttpStatusCode status, string overall)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(overall, body.GetProperty("status").GetString());
        return body.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Redis_outage_reports_degraded_readiness_with_200()
    {
        // The API degrades gracefully without Redis (SQL fallbacks, fail-open limits): it must stay in rotation.
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Redis:ConnectionString", "127.0.0.1:1,connectTimeout=300"));

        var checks = await ReadyChecksAsync(await NewClient(factory).GetAsync("/health/ready"), HttpStatusCode.OK, "Degraded");

        Assert.Equal("Degraded", checks["redis"]);
        Assert.Equal("Healthy", checks["sql-app"]);
    }

    [Fact]
    public async Task Unreachable_sql_login_reports_unhealthy_readiness_with_503()
    {
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Platform",
            "Server=127.0.0.1,1;Database=x;User Id=x;Password=x;Encrypt=false;Connect Timeout=1"));

        var checks = await ReadyChecksAsync(await NewClient(factory).GetAsync("/health/ready"), HttpStatusCode.ServiceUnavailable, "Unhealthy");

        Assert.Equal("Unhealthy", checks["sql-platform"]);
        Assert.Equal("Healthy", checks["sql-app"]);
        Assert.Equal("Healthy", checks["sql-identity"]);
    }

    [Fact]
    public async Task Users_of_tenant_A_never_see_tenant_B()
    {
        var (a, rooftopA) = await TenantAsync();
        var (b, rooftopB) = await TenantAsync();
        var userA = await SignInAsync(a);
        var userB = await SignInAsync(b);
        await AssignRoleAsync(a, userA.UserId, rooftopA, "Sales");
        await AssignRoleAsync(b, userB.UserId, rooftopB, "Sales");

        foreach (var (user, tenant, rooftop, other) in new[] { (userA, a, rooftopA, b), (userB, b, rooftopB, a) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            request.Headers.Add("X-Tenant-Id", other.ToString()); // ignored: the tenant comes from the account link only
            var me = await JsonAsync(await user.Client.SendAsync(request));
            Assert.Equal(tenant, me.GetProperty("tenantId").GetGuid());
            Assert.Equal(user.UserId, me.GetProperty("userId").GetGuid());
            Assert.Equal([rooftop], me.GetProperty("rooftops").EnumerateArray().Select(r => r.GetProperty("rooftopId").GetGuid()).ToArray());
        }
    }

    [Fact]
    public async Task Operator_reaches_account_endpoints_but_not_tenant_endpoints()
    {
        var email = TestSignIn.NewEmail();
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var created = await users.CreateAsync(new IdentityAccount
            {
                UserName = email, Email = email, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow,
            }, TestSignIn.Password);
            Assert.True(created.Succeeded);
        }

        var client = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(client, email, TestSignIn.Password)).MfaEnrollmentRequired);
        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Forbidden, MfaEnrollmentRequired);
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        Assert.Equal(10, (await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()))).Count);

        await ProblemAsync(await client.GetAsync("/api/me"), HttpStatusCode.Forbidden, TenantAccessDenied);
    }

    [Fact]
    public async Task Logs_carry_correlation_and_tenant_but_no_credentials_or_personal_data()
    {
        var (t, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var correlation = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Add(CorrelationMiddleware.HeaderName, correlation.ToString());
        Assert.Equal(HttpStatusCode.OK, (await user.Client.SendAsync(request)).StatusCode);

        var entries = _api.Logs.Entries;
        var inRequest = entries.Where(e => Equals(e.Scope("CorrelationId")?.ToString(), correlation.ToString())).ToList();
        Assert.NotEmpty(inRequest);
        Assert.Contains(inRequest, e => Equals(e.Scope("TenantId")?.ToString(), t.ToString()) && Equals(e.Scope("UserId")?.ToString(), user.UserId.ToString()));

        var secrets = new[] { user.Email, user.Password, user.AuthenticatorKey }.Concat(user.RecoveryCodes);
        foreach (var entry in entries)
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, entry.AllText, StringComparison.OrdinalIgnoreCase);
    }
}
