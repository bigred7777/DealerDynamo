using System.Net;
using System.Net.WebSockets;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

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

        // The control survived those checks (they ran at least once after the changes) and was never closed.
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, controlListener.Connection.State);
        Assert.False(controlListener.Closed.IsCompleted);
        Assert.DoesNotContain(api.Logs.Entries, e => e.Message.Contains("connection closed", StringComparison.Ordinal)
                                                     && e.Message.Contains(control.AccountId.ToString("D"), StringComparison.Ordinal));
    }
}
