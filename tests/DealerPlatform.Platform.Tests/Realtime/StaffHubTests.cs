using System.Net;
using System.Net.WebSockets;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using System.Collections.Concurrent;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>
/// Chat plan Task 5 (C17): the staff hub at <c>/hubs/staff</c>. Only a full (MFA-done) staff session from an allowed origin opens it, never with
/// the "view as" headers; dealership users are refused there, and staff stay refused on every other hub path. A live staff connection is
/// re-checked every interval: still an account, same security stamp, still staff, two-factor still on.
/// </summary>
[Collection("platform")]
public sealed class StaffHubTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ImpersonationHeader = "X-Impersonate-Tenant";
    private const string SessionHeader = "X-Impersonation-Session";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Staff hub " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private static Task<WebSocket> Handshake(
        WebApplicationFactory<ApiEntryPoint> api, CookieContainer? cookies, string path, string? origin = RealtimeClients.SameOrigin,
        IReadOnlyDictionary<string, string>? headers = null) =>
        RealtimeClients.HandshakeAsync(api, cookies, origin, headers, path: path);

    /// <summary>The handshake is refused with <paramref name="status"/> (the TestServer client reports it in the message).</summary>
    private static async Task RefusedAsync(Func<Task<WebSocket>> handshake, HttpStatusCode status)
    {
        var e = await Assert.ThrowsAnyAsync<Exception>(handshake);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), e.Message, StringComparison.Ordinal);
    }

    private static async Task OpenAsync(Func<Task<WebSocket>> handshake)
    {
        using var socket = await handshake();
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    /// <summary>The negotiate POST with an allowed origin (no antiforgery token: a refusal comes first).</summary>
    private static async Task<HttpStatusCode> NegotiateAsync(HttpClient client, string path, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "/negotiate?negotiateVersion=1");
        request.Headers.Add("Origin", RealtimeClients.SameOrigin);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.Add(name, value);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private async Task<int> ImpersonateRowsAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Impersonate'", ("@t", tenantId)))!;
    }

    [Fact]
    public async Task Staff_hub_refuses_dealership_users_and_view_as()
    {
        var t = await TenantAsync();
        var user = await RealtimeClients.SignInAsync(_api, Sql, t);
        var op = await RealtimeClients.SignInOperatorAsync(_api);
        var view = new Dictionary<string, string> { [ImpersonationHeader] = t.ToString() };

        // A dealership user: refused on the staff hub and its negotiate route, before anything about their dealership is read; with the
        // "view as" header too. Their own hub still opens.
        await RefusedAsync(() => Handshake(_api, user.Cookies, RealtimeSetup.StaffPath), HttpStatusCode.Forbidden);
        await RefusedAsync(() => Handshake(_api, user.Cookies, RealtimeSetup.StaffPath, headers: view), HttpStatusCode.Forbidden);
        await RefusedAsync(() => Handshake(_api, user.Cookies, "/HUBS/Staff"), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, await NegotiateAsync(user.User.Client, RealtimeSetup.StaffPath));
        // Refused by the tenant resolution itself (not only by the hub's policy), once per attempt without the header.
        Assert.Equal(3, _api.Logs.Entries.Count(e => e.Message.Contains("Tenant access denied: non-operator on the staff hub", StringComparison.Ordinal)));
        await OpenAsync(() => Handshake(_api, user.Cookies, RealtimeSetup.NotificationsPath));

        // Staff with "view as", or with only the session header: refused. Without: the staff hub opens (in any letter case).
        await RefusedAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath, headers: view), HttpStatusCode.Forbidden);
        await RefusedAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath,
            headers: new Dictionary<string, string> { [SessionHeader] = Guid.NewGuid().ToString() }), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, await NegotiateAsync(op.Client, RealtimeSetup.StaffPath, view));
        await OpenAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath));
        await OpenAsync(() => Handshake(_api, op.Cookies, "/Hubs/STAFF"));

        // Staff stay refused on every other hub path, the dealership hub included, with or without the header.
        foreach (var path in new[] { RealtimeSetup.NotificationsPath, RealtimeSetup.StaffPath + "/", RealtimeSetup.StaffPath + "/other", "/hubs/staffx", "/hubs/other" })
        {
            await RefusedAsync(() => Handshake(_api, op.Cookies, path), HttpStatusCode.Forbidden);
            await RefusedAsync(() => Handshake(_api, op.Cookies, path, headers: view), HttpStatusCode.Forbidden);
        }
        Assert.Equal(HttpStatusCode.Forbidden, await NegotiateAsync(op.Client, RealtimeSetup.NotificationsPath));

        // No hub path ever impersonates: not one Impersonate audit row.
        Assert.Equal(0, await ImpersonateRowsAsync(t));
    }

    [Fact]
    public async Task Staff_hub_refuses_a_foreign_origin_and_an_mfa_pending_session()
    {
        var op = await RealtimeClients.SignInOperatorAsync(_api);
        await RefusedAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath, "https://evil.example"), HttpStatusCode.Forbidden);
        await RefusedAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath, "null"), HttpStatusCode.Forbidden);
        await RefusedAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath, origin: null), HttpStatusCode.Forbidden);
        using (var negotiate = new HttpRequestMessage(HttpMethod.Post, RealtimeSetup.StaffPath + "/negotiate?negotiateVersion=1"))
        {
            negotiate.Headers.Add("Origin", "https://evil.example");
            using var response = await op.Client.SendAsync(negotiate);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        // Signed out: 401.
        await RefusedAsync(() => Handshake(_api, null, RealtimeSetup.StaffPath), HttpStatusCode.Unauthorized);
        await RefusedAsync(() => Handshake(_api, new CookieContainer(), RealtimeSetup.StaffPath), HttpStatusCode.Unauthorized);

        // A staff account that has signed in with its password but not enrolled an authenticator: the restricted state is refused.
        var email = TestSignIn.NewEmail();
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().CreateAsync(
                new IdentityAccount { UserName = email, Email = email, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow },
                TestSignIn.Password);
            Assert.True(created.Succeeded);
        }
        var pending = new CookieContainer();
        Assert.True((await TestSignIn.LoginAsync(RealtimeClients.NewClient(_api, pending), email, TestSignIn.Password)).MfaEnrollmentRequired);
        await RefusedAsync(() => Handshake(_api, pending, RealtimeSetup.StaffPath), HttpStatusCode.Forbidden);

        // Control: the full session from the same origin opens.
        await OpenAsync(() => Handshake(_api, op.Cookies, RealtimeSetup.StaffPath));
    }

    [Fact]
    public async Task A_revoked_staff_sign_in_closes_the_staff_connection_within_one_interval()
    {
        // A 1 s re-validation interval keeps the test short; production uses 60 s.
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:RevalidationInterval", "00:00:01"));
        _ = factory.Server;

        async Task<(CookieOperator Op, Listener Listener)> StaffAsync()
        {
            var cookies = new CookieContainer();
            var op = await OperatorSignIn.CreateAsync(factory.Services, () => RealtimeClients.NewClient(factory, cookies), api.Time);
            return (new CookieOperator(op, cookies), await RealtimeClients.ConnectAsync(factory, cookies, path: RealtimeSetup.StaffPath));
        }

        var (control, controlListener) = await StaffAsync();
        var (stamped, stampedListener) = await StaffAsync();
        var (demoted, demotedListener) = await StaffAsync();
        var (deleted, deletedListener) = await StaffAsync();
        var (unenrolled, unenrolledListener) = await StaffAsync();
        await using var _1 = controlListener;
        await using var _2 = stampedListener;
        await using var _3 = demotedListener;
        await using var _4 = deletedListener;
        await using var _5 = unenrolledListener;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            async Task<IdentityAccount> Find(CookieOperator op) => (await accounts.FindByIdAsync(op.AccountId.ToString("D")))!;

            Assert.True((await accounts.UpdateSecurityStampAsync(await Find(stamped))).Succeeded);
            // Flag and two-factor cleared through UpdateAsync, which keeps the security stamp: each check must hold on its own.
            var demotedAccount = await Find(demoted);
            var stampBefore = demotedAccount.SecurityStamp;
            demotedAccount.IsPlatformOperator = false;
            Assert.True((await accounts.UpdateAsync(demotedAccount)).Succeeded);
            Assert.Equal(stampBefore, (await Find(demoted)).SecurityStamp);
            var unenrolledAccount = await Find(unenrolled);
            stampBefore = unenrolledAccount.SecurityStamp;
            unenrolledAccount.TwoFactorEnabled = false;
            Assert.True((await accounts.UpdateAsync(unenrolledAccount)).Succeeded);
            Assert.Equal(stampBefore, (await Find(unenrolled)).SecurityStamp);
            Assert.True((await accounts.DeleteAsync(await Find(deleted))).Succeeded);
        }

        // Each closes at the next check, well within 10 s, for its own reason.
        foreach (var (listener, op, reason) in new[]
                 {
                     (stampedListener, stamped, "security stamp changed"), (demotedListener, demoted, "no longer a staff account"),
                     (deletedListener, deleted, "account gone"), (unenrolledListener, unenrolled, "two-factor off"),
                 })
        {
            await listener.Closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(api.Logs.Entries, e => e.Message.Contains($"Staff hub connection closed ({reason})", StringComparison.Ordinal)
                                                   && e.Message.Contains(op.AccountId.ToString("D"), StringComparison.Ordinal));
        }

        // The control was not closed by the checks that closed the others: still connected, and no close logged for its account.
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, controlListener.Connection.State);
        Assert.False(controlListener.Closed.IsCompleted);
        Assert.DoesNotContain(api.Logs.Entries, e => e.Message.Contains("connection closed", StringComparison.Ordinal)
                                                     && e.Message.Contains(control.AccountId.ToString("D"), StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- each refusal layer alone (fix round 1)
    // The test host maps the staff hub twice more outside /hubs (TestHubs), where tenant resolution's hub rules do not apply: once exactly as
    // production does (same function: options and operator policy), once under the default policy. So the middleware is out of the way and
    // the layer under test is the only one left.

    private const string AbortedLog = "Staff hub connection without a full staff session aborted";

    [Fact]
    public async Task The_operator_policy_alone_refuses_a_dealership_user()
    {
        var user = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());

        await RefusedAsync(() => Handshake(_api, user.Cookies, TestHubs.StaffPolicyPath), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, await NegotiateAsync(user.User.Client, TestHubs.StaffPolicyPath));
        // Refused by the policy: the middleware let it through (it is not on the staff path) and the hub was never reached.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Message.Contains("non-operator on the staff hub", StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Message.Contains(AbortedLog, StringComparison.Ordinal));
        // (No staff control on this path: tenant resolution lets staff through on /hubs/staff only. Staff opening the production mapping is
        // covered above.)
    }

    /// <summary>A legitimate staff connection hears a sentinel to the staff group; <paramref name="bad"/>, closed, heard nothing.</summary>
    private async Task NeverInStaffGroupAsync(Listener bad, Listener staff)
    {
        await bad.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(_api.Logs.Entries, e => e.Message.Contains(AbortedLog, StringComparison.Ordinal));
        var marker = await RealtimeClients.SentinelAsync<StaffHub>(_api, StaffHub.StaffGroup);
        await staff.WaitForSentinelsAsync([marker], TimeSpan.FromSeconds(10));
        Assert.Empty(bad.Chat);
    }

    [Fact]
    public async Task The_hub_check_alone_aborts_a_dealership_user()
    {
        var user = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());
        var op = await RealtimeClients.SignInOperatorAsync(_api);
        await using var staff = await RealtimeClients.ConnectAsync(_api, op.Cookies, path: RealtimeSetup.StaffPath);
        await RealtimeClients.WaitForGroupsAsync(platform, _api, StaffHub.StaffGroup);

        // Past the middleware (not the staff path) and the default policy (a full session): the handshake completes, then the hub aborts.
        await using var bad = await RealtimeClients.ConnectAsync(_api, user.Cookies, path: TestHubs.StaffOpenPath);
        await NeverInStaffGroupAsync(bad, staff);
    }

    [Fact]
    public async Task The_hub_check_alone_aborts_view_as()
    {
        var t = await TenantAsync();
        var op = await RealtimeClients.SignInOperatorAsync(_api);
        await using var staff = await RealtimeClients.ConnectAsync(_api, op.Cookies, path: RealtimeSetup.StaffPath);
        await RealtimeClients.WaitForGroupsAsync(platform, _api, StaffHub.StaffGroup);

        // Off the hub paths, tenant resolution admits staff with the header (read-only impersonation of the GET handshake); the hub aborts.
        var view = new Dictionary<string, string> { [ImpersonationHeader] = t.ToString() };
        await using var bad = await RealtimeClients.ConnectAsync(_api, op.Cookies, path: TestHubs.StaffOpenPath, headers: view);
        await NeverInStaffGroupAsync(bad, staff);
    }

    // ---------------------------------------------------------------- a staff re-check that cannot complete (fix round 1)

    /// <summary>Per account, which stamp checks fail (by call number, from 1), and a signal when a given call starts.</summary>
    public sealed class StampCheckScript
    {
        private readonly ConcurrentDictionary<Guid, Account> _accounts = new();

        public void Script(Guid accountId, Func<int, bool> fails) => _accounts[accountId] = new Account(fails);

        internal Account? For(Guid accountId) => _accounts.GetValueOrDefault(accountId);

        public Task CallStartedAsync(Guid accountId, int call) => _accounts[accountId].Started(call);

        internal sealed class Account(Func<int, bool> fails)
        {
            private readonly ConcurrentDictionary<int, TaskCompletionSource> _started = new();
            private int _calls;

            public Task Started(int call) => _started.GetOrAdd(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

            /// <summary>Counts a call and says whether it fails.</summary>
            public bool Next()
            {
                var call = Interlocked.Increment(ref _calls);
                var fail = fails(call);
                _started.GetOrAdd(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                return fail;
            }
        }
    }

    /// <summary>The real sign-in manager, except that the stamp check of a scripted account throws on its scripted calls (an identity outage).</summary>
    public sealed class ScriptedSignInManager(
        UserManager<IdentityAccount> users, IHttpContextAccessor accessor, IUserClaimsPrincipalFactory<IdentityAccount> claims,
        IOptions<IdentityOptions> options, ILogger<SignInManager<IdentityAccount>> logger, IAuthenticationSchemeProvider schemes,
        IUserConfirmation<IdentityAccount> confirmation, StampCheckScript script)
        : SignInManager<IdentityAccount>(users, accessor, claims, options, logger, schemes, confirmation)
    {
        public override Task<bool> ValidateSecurityStampAsync(IdentityAccount? user, string? securityStamp) =>
            user is not null && script.For(user.Id) is { } account && account.Next()
                ? throw new InvalidOperationException("The identity database is unreachable.")
                : base.ValidateSecurityStampAsync(user, securityStamp);
    }

    [Fact]
    public async Task Three_failed_staff_rechecks_in_a_row_close_the_connection()
    {
        var script = new StampCheckScript();
        await using var api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton(script);
                services.AddScoped<SignInManager<IdentityAccount>, ScriptedSignInManager>();
            },
        };
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:RevalidationInterval", "00:00:01"));
        var t = await TenantAsync();

        var staffCookies = new CookieContainer();
        var op = await OperatorSignIn.CreateAsync(factory.Services, () => RealtimeClients.NewClient(factory, staffCookies), api.Time);
        var userCookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(Sql, () => RealtimeClients.NewClient(factory, userCookies), t, api.Time);
        Guid userAccount;
        await using (var scope = factory.Services.CreateAsyncScope())
            userAccount = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByEmailAsync(user.Email))!.Id;

        // Staff: fail, fail, succeed (the count starts again), then fail from there on. A dealership connection: every check fails.
        script.Script(op.AccountId, call => call != 3);
        script.Script(userAccount, _ => true);
        await using var staff = await RealtimeClients.ConnectAsync(factory, staffCookies, path: RealtimeSetup.StaffPath);
        await using var dealer = await RealtimeClients.ConnectAsync(factory, userCookies);
        var window = TimeSpan.FromSeconds(15);

        // Two failures: still open (the third check has started, so the loop went on after the second).
        await script.CallStartedAsync(op.AccountId, 3).WaitAsync(window);
        Assert.False(staff.Closed.IsCompleted);
        // The success reset the count: two more failures still keep it open...
        await script.CallStartedAsync(op.AccountId, 6).WaitAsync(window);
        Assert.False(staff.Closed.IsCompleted);
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, staff.Connection.State);
        // ...and the third in a row closes it.
        await staff.Closed.WaitAsync(window);
        Assert.Contains(api.Logs.Entries, e => e.Message.Contains($"Staff hub connection closed (re-check failed {ConnectionRevalidator.StaffFailureLimit} times in a row): account {op.AccountId:D}", StringComparison.Ordinal));
        Assert.Equal(5, api.Logs.Entries.Count(e => e.Message.Contains("Staff hub connection check failed", StringComparison.Ordinal)
                                                    && e.Message.Contains(op.AccountId.ToString("D"), StringComparison.Ordinal)));

        // A dealership connection keeps the outage-tolerant behaviour: open after more failed checks than that.
        await script.CallStartedAsync(userAccount, ConnectionRevalidator.StaffFailureLimit + 2).WaitAsync(window);
        Assert.False(dealer.Closed.IsCompleted);
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, dealer.Connection.State);
    }
}
