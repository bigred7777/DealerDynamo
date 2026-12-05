using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>A user signed in through the real account endpoints whose cookies are reachable (for the WebSocket handshake).</summary>
public sealed record CookieUser(SignedInUser User, CookieContainer Cookies)
{
    public Guid TenantId => User.TenantId;
    public Guid UserId => User.UserId;
}

/// <summary>One <c>notify(type, payload)</c> received by a client.</summary>
public sealed record Notification(string Type, JsonElement Payload)
{
    public Guid? Guid(string property) =>
        Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(property, out var v) && v.TryGetGuid(out var g) ? g : null;
}

/// <summary>
/// Connects SignalR clients to the test host's notifications hub over the TestServer's WebSocket client (WebSockets only, no
/// negotiation, as the SPA does), carrying a user's cookies and an <c>Origin</c> header.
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

    /// <summary>The raw WebSocket handshake to the hub. Throws (with the status code in the message) when the host refuses it.</summary>
    public static Task<WebSocket> HandshakeAsync(
        WebApplicationFactory<ApiEntryPoint> api, CookieContainer? cookies, string? origin = SameOrigin, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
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
        return client.ConnectAsync(new Uri($"wss://localhost{RealtimeSetup.NotificationsPath}"), ct);
    }

    /// <summary>A started hub connection that records every <c>notify</c>.</summary>
    public static async Task<Listener> ConnectAsync(WebApplicationFactory<ApiEntryPoint> api, CookieContainer cookies, string origin = SameOrigin)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl($"https://localhost{RealtimeSetup.NotificationsPath}", HttpTransportType.WebSockets, o =>
            {
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (_, ct) => await HandshakeAsync(api, cookies, origin, ct: ct);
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
    public static async Task WaitForGroupsAsync(PlatformFixture platform, params string[] groups)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(platform.Redis.ConnectionString);
        var server = redis.GetServers()[0];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        foreach (var group in groups)
        {
            while ((await server.SubscriptionChannelsAsync(RedisChannel.Pattern("*:group:" + group))).Length == 0)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"No backplane subscription for group {group}.");
                await Task.Delay(25);
            }
        }
    }

    public static async Task InvalidateTenantAsync(ApiFactory api, Guid tenantId) =>
        await api.Services.GetRequiredService<DealerPlatform.Caching.ITenantSettingsCache>().InvalidateAsync(tenantId, default);
}

/// <summary>Records a hub connection's notifications and lets a test wait for one, or for the connection to close.</summary>
public sealed class Listener : IAsyncDisposable
{
    private readonly ConcurrentQueue<Notification> _received = new();
    private readonly ConcurrentQueue<Notification> _assigned = new();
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

    public Task Closed => _closed.Task;

    /// <summary>The first notification (already received or arriving within <paramref name="timeout"/>) that matches.</summary>
    public Task<Notification> WaitForAsync(Func<Notification, bool> match, TimeSpan timeout) => WaitAsync(_received, match, timeout);

    /// <summary>The first <c>assigned</c> (already received or arriving within <paramref name="timeout"/>) that matches.</summary>
    public Task<Notification> WaitForAssignedAsync(Func<Notification, bool> match, TimeSpan timeout) => WaitAsync(_assigned, match, timeout);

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
                throw new TimeoutException($"No matching notification within {timeout}; received: {string.Join(", ", Received.Select(n => n.Type + " " + n.Payload.GetRawText()))}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        _arrived.Dispose();
    }
}
