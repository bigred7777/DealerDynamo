using System.Net;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>
/// Both hubs over real HTTP/2 (a browser against the production build: Kestrel with TLS and ALPN, the WebSocket opened with an extended
/// CONNECT, RFC 8441) and over HTTP/1.1 (Upgrade): the right account is accepted either way, and every refusal holds the same either way.
/// TestServer's WebSocket client speaks neither, so the API runs on a Kestrel listener here (<see cref="KestrelHubs"/>).
/// </summary>
[Collection("platform")]
public sealed class Http2HubTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly Version Http2 = HttpVersion.Version20;
    private static readonly Version Http11 = HttpVersion.Version11;
    private static readonly Version[] Versions = [Http2, Http11];

    private readonly ApiFactory _api = new(platform);
    private Uri _base = null!;

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync()
    {
        _base = KestrelHubs.Start(_api);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(CookieUser User, Guid TenantId)> DealerAsync()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "H2 " + Guid.NewGuid().ToString("N")[..10]);
        var cookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(Sql, () => KestrelHubs.NewClient(_base, cookies), tenantId, _api.Time);
        return (new CookieUser(user, cookies), tenantId);
    }

    private async Task<CookieOperator> OperatorAsync()
    {
        var cookies = new CookieContainer();
        var op = await OperatorSignIn.CreateAsync(_api.Services, () => KestrelHubs.NewClient(_base, cookies), _api.Time);
        return new CookieOperator(op, cookies);
    }

    private async Task<KestrelHubs.Handshake> HandshakeAsync(
        string path, Version version, CookieContainer? cookies, string? origin = null, IReadOnlyDictionary<string, string>? headers = null) =>
        await KestrelHubs.HandshakeAsync(_base, path, version, cookies, origin, headers);

    private static HttpStatusCode Accepted(Version version) => version == Http2 ? HttpStatusCode.OK : HttpStatusCode.SwitchingProtocols;

    /// <summary>The handshake over each version answers <paramref name="status"/> and opens nothing.</summary>
    private async Task RefusedAsync(string path, CookieContainer? cookies, HttpStatusCode status, string? origin = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        foreach (var version in Versions)
        {
            using var handshake = await HandshakeAsync(path, version, cookies, origin, headers);
            Assert.False(handshake.Accepted, $"{path} over HTTP/{version} was accepted");
            Assert.True(status == handshake.Status, $"{path} over HTTP/{version}: expected {(int)status}, got {(int)handshake.Status}");
        }
    }

    private async Task<int> ImpersonateRowsAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Impersonate'", ("@t", tenantId)))!;
    }

    [Fact]
    public async Task Both_hubs_accept_the_right_account_over_http2_and_http11()
    {
        var (dealer, tenantId) = await DealerAsync();
        var op = await OperatorAsync();

        foreach (var version in Versions)
        {
            // The raw handshake: accepted with the version's own success status.
            using (var raw = await HandshakeAsync(RealtimeSetup.NotificationsPath, version, dealer.Cookies))
                Assert.True(raw.Accepted && raw.Status == Accepted(version), $"notifications over HTTP/{version}: {(int)raw.Status}");
            using (var raw = await HandshakeAsync(RealtimeSetup.StaffPath, version, op.Cookies))
                Assert.True(raw.Accepted && raw.Status == Accepted(version), $"staff over HTTP/{version}: {(int)raw.Status}");

            // A full SignalR connection on each hub, past OnConnectedAsync and in its groups: a nudge to the group arrives.
            await using var dealerHub = await KestrelHubs.ConnectAsync(_base, RealtimeSetup.NotificationsPath, version, dealer.Cookies);
            await using var staffHub = await KestrelHubs.ConnectAsync(_base, RealtimeSetup.StaffPath, version, op.Cookies);
            await RealtimeClients.ConnectedAsync(dealerHub);
            await RealtimeClients.ConnectedAsync(staffHub);
            await dealerHub.WaitForSentinelsAsync([await RealtimeClients.SentinelAsync<NotificationsHub>(_api, NotificationsHub.UserGroup(dealer.UserId))], TimeSpan.FromSeconds(10));
            await staffHub.WaitForSentinelsAsync([await RealtimeClients.SentinelAsync<StaffHub>(_api, StaffHub.StaffGroup)], TimeSpan.FromSeconds(10));
            Assert.False(dealerHub.Closed.IsCompleted);
            Assert.False(staffHub.Closed.IsCompleted);
        }
        Assert.Equal(0, await ImpersonateRowsAsync(tenantId));
    }

    [Fact]
    public async Task Every_hub_refusal_holds_over_http2_as_over_http11()
    {
        var (dealer, tenantId) = await DealerAsync();
        var op = await OperatorAsync();
        var view = new Dictionary<string, string> { ["X-Impersonate-Tenant"] = tenantId.ToString() };
        string[] hubs = [RealtimeSetup.NotificationsPath, RealtimeSetup.StaffPath];

        foreach (var hub in hubs)
        {
            // A foreign origin, or none: 403 before anything else. Signed out: 401.
            await RefusedAsync(hub, dealer.Cookies, HttpStatusCode.Forbidden, origin: "https://evil.example");
            await RefusedAsync(hub, op.Cookies, HttpStatusCode.Forbidden, origin: "https://evil.example");
            await RefusedAsync(hub, dealer.Cookies, HttpStatusCode.Forbidden, origin: KestrelHubs.NoOrigin);
            await RefusedAsync(hub, op.Cookies, HttpStatusCode.Forbidden, origin: KestrelHubs.NoOrigin);
            await RefusedAsync(hub, null, HttpStatusCode.Unauthorized);
            // "View as" on either hub, from staff or from a dealership user.
            await RefusedAsync(hub, op.Cookies, HttpStatusCode.Forbidden, headers: view);
            await RefusedAsync(hub, dealer.Cookies, HttpStatusCode.Forbidden, headers: view);
        }

        // Each hub refuses the other audience.
        await RefusedAsync(RealtimeSetup.StaffPath, dealer.Cookies, HttpStatusCode.Forbidden);
        await RefusedAsync(RealtimeSetup.NotificationsPath, op.Cookies, HttpStatusCode.Forbidden);
        // Staff only on exactly /hubs/staff.
        foreach (var path in new[] { RealtimeSetup.StaffPath + "/", RealtimeSetup.StaffPath + "/other", "/hubs/staffx", "/hubs/other" })
            await RefusedAsync(path, op.Cookies, HttpStatusCode.Forbidden);

        // MFA pending (password signed in, no authenticator yet): a dealership user and a staff account.
        var pendingDealer = new CookieContainer();
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, tenantId);
        var client = KestrelHubs.NewClient(_base, pendingDealer);
        await TestSignIn.AcceptInviteAsync(client, await TestSignIn.InviteAsync(Sql, tenantId, userId));
        Assert.True((await TestSignIn.LoginAsync(client, email, TestSignIn.Password)).MfaEnrollmentRequired);
        await RefusedAsync(RealtimeSetup.NotificationsPath, pendingDealer, HttpStatusCode.Forbidden);

        var staffEmail = TestSignIn.NewEmail();
        await using (var scope = _api.Services.CreateAsyncScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().CreateAsync(
                new IdentityAccount { UserName = staffEmail, Email = staffEmail, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow },
                TestSignIn.Password)).Succeeded);
        var pendingStaff = new CookieContainer();
        Assert.True((await TestSignIn.LoginAsync(KestrelHubs.NewClient(_base, pendingStaff), staffEmail, TestSignIn.Password)).MfaEnrollmentRequired);
        await RefusedAsync(RealtimeSetup.StaffPath, pendingStaff, HttpStatusCode.Forbidden);

        // No hub request ever impersonated.
        Assert.Equal(0, await ImpersonateRowsAsync(tenantId));
    }

    [Fact]
    public async Task An_http2_websocket_connect_anywhere_else_is_refused_as_before()
    {
        // The hubs' exemption from the antiforgery check covers their connection endpoints only. An extended CONNECT anywhere else (an
        // endpoint, a hub's negotiate route, an unknown path) answers exactly what it answered before the fix: never accepted.
        var (dealer, tenantId) = await DealerAsync();
        var op = await OperatorAsync();
        var view = new Dictionary<string, string> { ["X-Impersonate-Tenant"] = tenantId.ToString() };
        foreach (var (cookies, path, headers, status) in new (CookieContainer?, string, Dictionary<string, string>?, HttpStatusCode)[]
                 {
                     (null, "/api/me", null, HttpStatusCode.Unauthorized),
                     (null, "/", null, HttpStatusCode.Unauthorized),
                     (dealer.Cookies, "/api/me", null, HttpStatusCode.BadRequest),
                     (dealer.Cookies, "/api/chat/summary", null, HttpStatusCode.BadRequest),
                     (dealer.Cookies, "/api/account/logout", null, HttpStatusCode.BadRequest),
                     (dealer.Cookies, "/no-such-path", null, HttpStatusCode.BadRequest),
                     (dealer.Cookies, RealtimeSetup.NotificationsPath + "/negotiate", null, HttpStatusCode.BadRequest),
                     (op.Cookies, RealtimeSetup.StaffPath + "/negotiate", null, HttpStatusCode.BadRequest),
                     (op.Cookies, "/ops/tenants", null, HttpStatusCode.BadRequest),
                     (op.Cookies, "/ops/me", null, HttpStatusCode.BadRequest),
                     // "View as" with a CONNECT is a write: refused as one.
                     (op.Cookies, "/api/settings", view, HttpStatusCode.Forbidden),
                 })
        {
            using var handshake = await HandshakeAsync(path, Http2, cookies, headers: headers);
            Assert.False(handshake.Accepted, $"{path} accepted");
            Assert.True(status == handshake.Status, $"{path}: expected {(int)status}, got {(int)handshake.Status}");
        }
    }

    [Fact]
    public async Task A_plain_http11_connect_to_a_hub_is_checked_for_a_token()
    {
        // The exemption needs a WebSocket request: an HTTP/1.1 CONNECT to a hub's own path (no extended CONNECT, so not a WebSocket
        // handshake) is a write like any other and answers the antiforgery refusal.
        var (dealer, _) = await DealerAsync();
        var op = await OperatorAsync();
        foreach (var (path, cookies) in new[] { (RealtimeSetup.NotificationsPath, dealer.Cookies), (RealtimeSetup.StaffPath, op.Cookies) })
        {
            var (status, body) = await KestrelHubs.RawHttp11Async(_base, "CONNECT", path, cookies);
            Assert.True(status == 400, $"CONNECT {path}: {status} {body}");
            Assert.Contains("https://dealer-platform/errors/antiforgery-invalid", body, StringComparison.Ordinal);
        }
    }
}
