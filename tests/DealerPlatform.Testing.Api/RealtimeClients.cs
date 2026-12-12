using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace DealerPlatform.Testing.Api;

/// <summary>A user signed in through the real account endpoints whose cookies are reachable (for the WebSocket handshake).</summary>
public sealed record CookieUser(SignedInUser User, CookieContainer Cookies)
{
    public Guid TenantId => User.TenantId;
    public Guid UserId => User.UserId;
}

/// <summary>A platform operator signed in through the real account endpoints whose cookies are reachable (for the staff hub handshake).</summary>
public sealed record CookieOperator(Operator Operator, CookieContainer Cookies)
{
    public HttpClient Client => Operator.Client;
    public Guid AccountId => Operator.AccountId;
}

/// <summary>One <c>notify(type, payload)</c> (or <c>assigned</c>, or <c>chat</c>) received by a client.</summary>
public sealed record Notification(string Type, JsonElement Payload)
{
    public Guid? Guid(string property) =>
        Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(property, out var v) && v.TryGetGuid(out var g) ? g : null;
}

/// <summary>
/// Connects SignalR clients to the test host's hubs over the TestServer's WebSocket client (WebSockets only, no negotiation, as the SPA
/// does), carrying a user's cookies and an <c>Origin</c> header. The notifications hub unless a path is given (chat plan Task 5: the
/// staff hub, <see cref="RealtimeSetup.StaffPath"/>).
/// </summary>
public static class RealtimeClients
{
    public const string SameOrigin = "https://localhost";

    private static readonly Uri Base = new("https://localhost");

    public static HttpClient NewClient(WebApplicationFactory<ApiEntryPoint> api, CookieContainer cookies) =>
        api.CreateDefaultClient(Base, new CookieContainerHandler(cookies));

    /// <summary>A tenant user (enrolled authenticator, full session) whose cookie container the test holds.</summary>
    public static async Task<CookieUser> SignInAsync(ApiFactory api, SqlServerFixture sql, Guid tenantId)
    {
        var cookies = new CookieContainer();
        var user = await TestSignIn.CreateAsync(sql, () => NewClient(api, cookies), tenantId, api.Time);
        return new CookieUser(user, cookies);
    }

    /// <summary>A platform operator (enrolled authenticator, full session) whose cookie container the test holds.</summary>
    public static async Task<CookieOperator> SignInOperatorAsync(ApiFactory api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var cookies = new CookieContainer();
        var op = await OperatorSignIn.CreateAsync(api.Services, () => NewClient(api, cookies), api.Time);
        return new CookieOperator(op, cookies);
    }

    /// <summary>
    /// The raw WebSocket handshake to a hub (<paramref name="path"/>, default the notifications hub). Throws (with the status code in the
    /// message) when the host refuses it.
    /// </summary>
    public static Task<WebSocket> HandshakeAsync(
        WebApplicationFactory<ApiEntryPoint> api, CookieContainer? cookies, string? origin = SameOrigin, IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default, string? path = null)
    {
        var client = api.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            if (cookies is not null)
                request.Headers.Cookie = cookies.GetCookieHeader(Base);
            if (origin is not null)
                request.Headers.Origin = origin;
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
                request.Headers[name] = value;
        };
        return client.ConnectAsync(new Uri($"wss://localhost{path ?? RealtimeSetup.NotificationsPath}"), ct);
    }

    /// <summary>A started hub connection (<paramref name="path"/>, default the notifications hub) that records every message.</summary>
    public static async Task<Listener> ConnectAsync(
        WebApplicationFactory<ApiEntryPoint> api, CookieContainer cookies, string origin = SameOrigin, string? path = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var hubPath = path ?? RealtimeSetup.NotificationsPath;
        var connection = new HubConnectionBuilder()
            .WithUrl($"https://localhost{hubPath}", HttpTransportType.WebSockets, o =>
            {
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (_, ct) => await HandshakeAsync(api, cookies, origin, headers, ct, hubPath);
            })
            .Build();
        var listener = new Listener(connection);
        await connection.StartAsync();
        return listener;
    }

    /// <summary>
    /// Waits until the API process has subscribed to the backplane channels of these groups (it subscribes when the first
    /// connection joins a group, after the client's handshake completed), so a message sent now cannot miss the connection.
    /// </summary>
    public static Task WaitForGroupsAsync(PlatformFixture platform, params string[] groups) => WaitForPrefixedGroupsAsync(platform, "", groups);

    /// <summary>
    /// <see cref="WaitForGroupsAsync(PlatformFixture, string[])"/> for the backplane of this test host only (its channel prefix,
    /// <see cref="RealtimeSetup.ChannelPrefix"/>): needed for a group whose name is not unique to the test (chat plan Task 5: the staff
    /// group), which another host may also have subscribed.
    /// </summary>
    public static Task WaitForGroupsAsync(PlatformFixture platform, ApiFactory api, params string[] groups)
    {
        ArgumentNullException.ThrowIfNull(api);
        return WaitForPrefixedGroupsAsync(platform, RealtimeSetup.ChannelPrefix(api.RedisEnvironment), groups);
    }

    /// <summary>Whether this test host's backplane is subscribed to <paramref name="group"/> (some connection of the host is in it).</summary>
    public static async Task<bool> HasGroupSubscriptionAsync(PlatformFixture platform, ApiFactory api, string group)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(api);
        await using var redis = await ConnectionMultiplexer.ConnectAsync(platform.Redis.ConnectionString);
        var pattern = RedisChannel.Pattern(RealtimeSetup.ChannelPrefix(api.RedisEnvironment) + "*:group:" + group);
        return (await redis.GetServers()[0].SubscriptionChannelsAsync(pattern)).Length > 0;
    }

    /// <summary>
    /// Returns once the server has finished the connection's <c>OnConnectedAsync</c>: it reads a client's invocations only after that, so
    /// the answer to a call of a method no hub has (an error) comes after every group the connect joined.
    /// </summary>
    public static async Task ConnectedAsync(Listener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        await Assert.ThrowsAsync<HubException>(() => listener.Connection.InvokeAsync("TestBarrier"));
    }

    private static async Task WaitForPrefixedGroupsAsync(PlatformFixture platform, string channelPrefix, string[] groups)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(platform.Redis.ConnectionString);
        var server = redis.GetServers()[0];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        foreach (var group in groups)
        {
            while ((await server.SubscriptionChannelsAsync(RedisChannel.Pattern(channelPrefix + "*:group:" + group))).Length == 0)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"No backplane subscription for group {group}.");
                await Task.Delay(25);
            }
        }
    }

    /// <summary>The <c>chat</c> type of a test's sentinel (never sent by the host).</summary>
    public const string SentinelType = "test-sentinel";

    /// <summary>
    /// Sends a sentinel <c>chat(test-sentinel, {{ marker }})</c> to <paramref name="group"/> of <typeparamref name="THub"/> through the host's
    /// own hub context. The backplane delivers each group's messages in order, so once a connection has received the sentinel of every group it
    /// is in, it has received everything published to those groups before the sentinels: what it has not received by then, it never will.
    /// </summary>
    public static async Task<Guid> SentinelAsync<THub>(WebApplicationFactory<ApiEntryPoint> api, string group) where THub : Microsoft.AspNetCore.SignalR.Hub
    {
        ArgumentNullException.ThrowIfNull(api);
        var marker = Guid.NewGuid();
        await Microsoft.AspNetCore.SignalR.ClientProxyExtensions.SendAsync(
            api.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<THub>>().Clients.Group(group), ChatMethod, SentinelType, new { marker });
        return marker;
    }

    /// <summary>The client method of chat nudges on both hubs.</summary>
    public const string ChatMethod = "chat";

    public static async Task InvalidateTenantAsync(ApiFactory api, Guid tenantId) =>
        await api.Services.GetRequiredService<DealerPlatform.Caching.ITenantSettingsCache>().InvalidateAsync(tenantId, default);
}

/// <summary>Records a hub connection's notifications and lets a test wait for one, or for the connection to close.</summary>
public sealed class Listener : IAsyncDisposable
{
    private readonly ConcurrentQueue<Notification> _received = new();
    private readonly ConcurrentQueue<Notification> _assigned = new();
    private readonly ConcurrentQueue<Notification> _chat = new();
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Listener(HubConnection connection)
    {
        Connection = connection;
        connection.On<string, JsonElement>(NotificationsHub.NotifyMethod, (type, payload) =>
        {
            _received.Enqueue(new Notification(type, payload.Clone()));
            _arrived.Release();
        });
        connection.On<string, JsonElement>(NotificationsHub.AssignedMethod, (type, payload) =>
        {
            _assigned.Enqueue(new Notification(type, payload.Clone()));
            _arrived.Release();
        });
        connection.On<string, JsonElement>(RealtimeClients.ChatMethod, (type, payload) =>
        {
            _chat.Enqueue(new Notification(type, payload.Clone()));
            _arrived.Release();
        });
        connection.Closed += _ =>
        {
            _closed.TrySetResult();
            return Task.CompletedTask;
        };
    }

    public HubConnection Connection { get; }

    /// <summary>Every <c>notify</c> received.</summary>
    public IReadOnlyList<Notification> Received => [.. _received];

    /// <summary>Every <c>assigned</c> (the assignee's personal copy) received, kept apart from <see cref="Received"/>.</summary>
    public IReadOnlyList<Notification> Assigned => [.. _assigned];

    /// <summary>Every <c>chat</c> received (sentinels included), kept apart from <see cref="Received"/>.</summary>
    public IReadOnlyList<Notification> Chat => [.. _chat];

    /// <summary>Every <c>chat</c> received except test sentinels.</summary>
    public IReadOnlyList<Notification> Nudges => [.. _chat.Where(n => n.Type != RealtimeClients.SentinelType)];

    public Task Closed => _closed.Task;

    /// <summary>The first notification (already received or arriving within <paramref name="timeout"/>) that matches.</summary>
    public Task<Notification> WaitForAsync(Func<Notification, bool> match, TimeSpan timeout) => WaitAsync(_received, match, timeout);

    /// <summary>The first <c>assigned</c> (already received or arriving within <paramref name="timeout"/>) that matches.</summary>
    public Task<Notification> WaitForAssignedAsync(Func<Notification, bool> match, TimeSpan timeout) => WaitAsync(_assigned, match, timeout);

    /// <summary>The first <c>chat</c> (already received or arriving within <paramref name="timeout"/>) that matches.</summary>
    public Task<Notification> WaitForChatAsync(Func<Notification, bool> match, TimeSpan timeout) => WaitAsync(_chat, match, timeout);

    /// <summary>Waits for each sentinel (see <see cref="RealtimeClients.SentinelAsync{THub}"/>).</summary>
    public async Task WaitForSentinelsAsync(IEnumerable<Guid> markers, TimeSpan timeout)
    {
        foreach (var marker in markers)
            await WaitForChatAsync(n => n.Type == RealtimeClients.SentinelType && n.Guid("marker") == marker, timeout);
    }

    private async Task<Notification> WaitAsync(ConcurrentQueue<Notification> queue, Func<Notification, bool> match, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            if (queue.FirstOrDefault(match) is { } found)
                return found;
            try
            {
                await _arrived.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No matching notification within {timeout}; received: {string.Join(", ", queue.Select(n => n.Type + " " + n.Payload.GetRawText()))}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        _arrived.Dispose();
    }
}
