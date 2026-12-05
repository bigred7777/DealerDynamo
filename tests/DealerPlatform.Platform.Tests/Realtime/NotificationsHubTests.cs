using System.Net;
using System.Net.WebSockets;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>Who may open the notifications hub (Task 15, with the Task 12/14 review requirements): origin, session, tenant user.</summary>
[Collection("platform")]
public sealed class NotificationsHubTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Hub " + Guid.NewGuid().ToString("N")[..10])).TenantId;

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

    private async Task<int> ImpersonateRowsAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Impersonate'", ("@t", tenantId)))!;
    }

    [Fact]
    public async Task Hub_rejects_foreign_origin()
    {
        var user = await RealtimeClients.SignInAsync(_api, Sql, await TenantAsync());

        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, user.Cookies, "https://evil.example"), HttpStatusCode.Forbidden);
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, user.Cookies, "null"), HttpStatusCode.Forbidden);
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, user.Cookies, origin: null), HttpStatusCode.Forbidden);
        // The negotiate endpoint too, before antiforgery or anything else runs.
        using var negotiate = new HttpRequestMessage(HttpMethod.Post, RealtimeSetup.NotificationsPath + "/negotiate?negotiateVersion=1");
        negotiate.Headers.Add("Origin", "https://evil.example");
        var response = await user.User.Client.SendAsync(negotiate);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        // Same origin: accepted.
        await OpenAsync(() => RealtimeClients.HandshakeAsync(_api, user.Cookies));
    }

    [Fact]
    public async Task Hub_accepts_only_configured_origins_when_configured()
    {
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:AllowedOrigins:0", "https://app.example.test"));
        _ = factory.Server; // the host with the setting
        var cookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(Sql, () => factory.CreateDefaultClient(new Uri("https://localhost"), new CookieContainerHandler(cookies)),
            await TenantAsync(), api.Time);

        async Task<WebSocket> Handshake(string origin)
        {
            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = r =>
            {
                r.Headers.Cookie = cookies.GetCookieHeader(new Uri("https://localhost"));
                r.Headers.Origin = origin;
            };
            return await client.ConnectAsync(new Uri($"wss://localhost{RealtimeSetup.NotificationsPath}"), default);
        }

        await OpenAsync(() => Handshake("https://app.example.test"));
        await RefusedAsync(() => Handshake(RealtimeClients.SameOrigin), HttpStatusCode.Forbidden);
        Assert.NotNull(user);
    }

    [Fact]
    public async Task Unauthenticated_cannot_connect_to_hub()
    {
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, cookies: null), HttpStatusCode.Unauthorized);
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, new CookieContainer()), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Mfa_pending_session_cannot_connect_to_hub()
    {
        // Invite accepted and password signed in, authenticator not enrolled yet: the restricted state.
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        var client = RealtimeClients.NewClient(_api, cookies);
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, t);
        await TestSignIn.AcceptInviteAsync(client, await TestSignIn.InviteAsync(Sql, t, userId));
        Assert.True((await TestSignIn.LoginAsync(client, email, TestSignIn.Password)).MfaEnrollmentRequired);

        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, cookies), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Operator_cannot_connect_to_hub()
    {
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        await OperatorSignIn.CreateAsync(_api.Services, () => RealtimeClients.NewClient(_api, cookies), _api.Time);

        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, cookies), HttpStatusCode.Forbidden);
        // Impersonating: refused as well, and without impersonating (no Impersonate audit row).
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(_api, cookies,
            headers: new Dictionary<string, string> { ["X-Impersonate-Tenant"] = t.ToString() }), HttpStatusCode.Forbidden);
        Assert.Equal(0, await ImpersonateRowsAsync(t));
    }

    [Fact]
    public async Task Security_stamp_change_closes_live_connection()
    {
        // Global Review Focus 3: a password reset while the sign-in cookie is still valid is refused within 60 s, live hub
        // connections included. A 1 s re-validation interval keeps the test short; production uses 60 s.
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:RevalidationInterval", "00:00:01"));
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(Sql, () => RealtimeClients.NewClient(factory, cookies), t, api.Time);
        await using var listener = await RealtimeClients.ConnectAsync(factory, cookies);

        // Control: an unchanged stamp survives several checks.
        Assert.NotSame(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(2.5))));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var account = await accounts.FindByEmailAsync(user.Email);
            Assert.NotNull(account);
            var reset = await accounts.ResetPasswordAsync(account, await accounts.GeneratePasswordResetTokenAsync(account), "Another-Horse-7-Battery");
            Assert.True(reset.Succeeded);
        }

        // Closed at the next check, well within 10 s.
        Assert.Same(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Contains(api.Logs.Entries, e => e.Message.Contains("security stamp changed", StringComparison.Ordinal));

        // Once the cookie's own 60 s stamp validation runs, the old cookie cannot reconnect either.
        api.Time.Advance(TimeSpan.FromSeconds(61));
        await RefusedAsync(() => RealtimeClients.HandshakeAsync(factory, cookies), HttpStatusCode.Unauthorized);
    }

    /// <summary>A host re-validating every second, a signed-in tenant user and a live hub connection (its handshake warmed the caches).</summary>
    private async Task<(WebApplicationFactory<ApiEntryPoint> Factory, CookieUser User, Listener Listener)> LiveConnectionAsync(ApiFactory api)
    {
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:RevalidationInterval", "00:00:01"));
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(Sql, () => RealtimeClients.NewClient(factory, cookies), t, api.Time);
        var listener = await RealtimeClients.ConnectAsync(factory, cookies);
        // Control: nothing changed, so several checks pass.
        Assert.NotSame(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(2.5))));
        return (factory, new CookieUser(user, cookies), listener);
    }

    [Fact]
    public async Task Disabling_a_user_closes_live_connection_within_one_interval()
    {
        // I4: the check reads the user's status uncached, so the 60 s status cache (warm from the handshake, never invalidated
        // here) cannot keep a disabled user connected for up to two minutes.
        await using var api = new ApiFactory(platform);
        var (_, user, listener) = await LiveConnectionAsync(api);
        await using var _ = listener;

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, user.TenantId))
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.[User] SET Status = N'Disabled' WHERE Id = @u", ("@u", user.UserId)));

        Assert.Same(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Contains(api.Logs.Entries, e => e.Message.Contains("Hub connection closed (user not active)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Suspending_a_tenant_closes_live_connection_within_one_interval()
    {
        // I4: tenant status uncached too: no cache invalidation here, and the settings cache would stay warm for 30 + 30 s.
        await using var api = new ApiFactory(platform);
        var (_, user, listener) = await LiveConnectionAsync(api);
        await using var _ = listener;

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, user.TenantId))
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.Tenant SET Status = N'Suspended' WHERE Id = @t", ("@t", user.TenantId)));

        Assert.Same(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Contains(api.Logs.Entries, e => e.Message.Contains("Hub connection closed (tenant not active)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Live_connection_closes_when_its_sign_in_cookie_expires()
    {
        // I4: CloseOnAuthenticationExpiration. SignalR compares the ticket's expiry with the real clock, so the user signs in on a
        // host clock set back by almost the session lifetime: the cookie is valid for the host and expires in real time seconds later.
        await using var api = new ApiFactory(platform);
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        api.Time.Advance(-(DealerPlatform.Api.Auth.AuthSetup.SessionLifetime - TimeSpan.FromSeconds(8)));
        await TestSignIn.CreateAsync(Sql, () => RealtimeClients.NewClient(api, cookies), t, api.Time);
        await using var listener = await RealtimeClients.ConnectAsync(api, cookies);

        Assert.Same(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(20))));
        // Closed by SignalR's expiry check, not by the 60 s status re-validation.
        Assert.DoesNotContain(api.Logs.Entries, e => e.Message.Contains("Hub connection closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Suspended_tenant_user_is_refused_and_live_connection_is_closed()
    {
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseSetting("Realtime:RevalidationInterval", "00:00:01"));
        var t = await TenantAsync();
        var cookies = new CookieContainer();
        await TestSignIn.CreateAsync(Sql, () => factory.CreateDefaultClient(new Uri("https://localhost"), new CookieContainerHandler(cookies)), t, api.Time);

        var connection = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl($"https://localhost{RealtimeSetup.NotificationsPath}", Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets, o =>
            {
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (_, ct) =>
                {
                    var client = factory.Server.CreateWebSocketClient();
                    client.ConfigureRequest = r =>
                    {
                        r.Headers.Cookie = cookies.GetCookieHeader(new Uri("https://localhost"));
                        r.Headers.Origin = RealtimeClients.SameOrigin;
                    };
                    return await client.ConnectAsync(new Uri($"wss://localhost{RealtimeSetup.NotificationsPath}"), ct);
                };
            }).Build();
        await using var listener = new Listener(connection);
        await connection.StartAsync();

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.Tenant SET Status = N'Suspended' WHERE Id = @t", ("@t", t)));
        await factory.Services.GetRequiredService<DealerPlatform.Caching.ITenantSettingsCache>().InvalidateAsync(t, default);

        // The live connection is closed at the next re-validation, well within 10 s.
        Assert.Same(listener.Closed, await Task.WhenAny(listener.Closed, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Contains(api.Logs.Entries, e => e.Message.Contains("Hub connection closed", StringComparison.Ordinal));
        // And a new connection is refused.
        var refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = r =>
            {
                r.Headers.Cookie = cookies.GetCookieHeader(new Uri("https://localhost"));
                r.Headers.Origin = RealtimeClients.SameOrigin;
            };
            using var _ = await client.ConnectAsync(new Uri($"wss://localhost{RealtimeSetup.NotificationsPath}"), default);
        });
        Assert.Contains("403", refused.Message, StringComparison.Ordinal);
    }
}
