using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Chat;
using DealerPlatform.Caching;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 3: status (presence). A heartbeat (<c>PUT /api/chat/presence</c>, <c>active</c> or <c>away</c>) keeps a user Online for 75
/// seconds after the last <c>active</c> one, then Away until 150 seconds after the last heartbeat of any kind, then Offline, on the host's
/// clock (the tests move it). Sign-out (<c>DELETE /api/chat/presence</c>, and the account sign-out itself) clears it at once. Only a change
/// of what colleagues see is nudged; expiry is not. Redis failure never fails a request and reads as Offline.
/// </summary>
[Collection("platform")]
public sealed class ChatPresenceTests : IAsyncLifetime
{
    private const string ValidationType = "https://dealer-platform/errors/validation-failed";
    private const string RateLimitedType = "https://dealer-platform/errors/rate-limited";

    private readonly PlatformFixture _platform;
    private readonly RecordingChatNudges _nudges = new();
    private readonly ApiFactory _api;

    public ChatPresenceTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform) { ConfigureServices = services => services.AddSingleton<IChatNudges>(_nudges) };
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> PutPresenceAsync(SignedInUser user, string? state) =>
        user.Client.PutAsJsonAsync("/api/chat/presence", new { state });

    private static async Task HeartbeatAsync(SignedInUser user, string state) =>
        await JsonAsync(await PutPresenceAsync(user, state), HttpStatusCode.NoContent);

    private static async Task ClearAsync(SignedInUser user) =>
        await JsonAsync(await user.Client.DeleteAsync("/api/chat/presence"), HttpStatusCode.NoContent);

    /// <summary>The status of <paramref name="colleague"/> as <paramref name="viewer"/> sees it.</summary>
    private static async Task<string?> StatusAsync(SignedInUser viewer, SignedInUser colleague) =>
        (await JsonAsync(await viewer.Client.GetAsync("/api/chat/colleagues"))).EnumerateArray()
            .Single(c => c.GetProperty("userId").GetGuid() == colleague.UserId).GetProperty("status").GetString();

    private int Nudges(SignedInUser user) => _nudges.Entries.Count(n => n.Kind == "presence" && n.UserId == user.UserId);

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Status_is_online_then_away_then_offline_after_150_seconds()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2);
        Assert.Equal("Offline", await StatusAsync(d[0], d[1]));

        await HeartbeatAsync(d[1], "active");
        Assert.Equal("Online", await StatusAsync(d[0], d[1]));

        _api.Time.Advance(ChatPresence.OnlineFor);
        Assert.Equal("Away", await StatusAsync(d[0], d[1]));

        _api.Time.Advance(ChatPresence.Life - ChatPresence.OnlineFor);
        Assert.Equal("Offline", await StatusAsync(d[0], d[1]));

        // An away heartbeat alone (never active) is Away; it is not the clock that nudges.
        await HeartbeatAsync(d[0], "away");
        Assert.Equal("Away", await StatusAsync(d[1], d[0]));
        Assert.Equal(1, Nudges(d[1]));
        Assert.Equal(1, Nudges(d[0]));
    }

    [Fact]
    public async Task Two_tabs_do_not_flap()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2);
        // One tab in use (active), another hidden (away), each heartbeating; 30 seconds apart in turn.
        for (var i = 0; i < 8; i++)
        {
            await HeartbeatAsync(d[1], i % 2 == 0 ? "active" : "away");
            Assert.Equal("Online", await StatusAsync(d[0], d[1]));
            _api.Time.Advance(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(1, Nudges(d[1]));
    }

    [Fact]
    public async Task Sign_out_clears_status_at_once()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 3);
        await HeartbeatAsync(d[1], "active");
        await HeartbeatAsync(d[2], "away");
        Assert.Equal("Online", await StatusAsync(d[0], d[1]));
        Assert.Equal("Away", await StatusAsync(d[0], d[2]));

        // The web app's own call before signing out.
        await ClearAsync(d[1]);
        Assert.Equal("Offline", await StatusAsync(d[0], d[1]));
        Assert.Equal(2, Nudges(d[1]));

        // The account sign-out clears it too, without the app's call.
        Assert.Equal(HttpStatusCode.NoContent, (await d[2].Client.PostAsync("/api/account/logout", null)).StatusCode);
        Assert.Equal("Offline", await StatusAsync(d[0], d[2]));
        Assert.Equal(2, Nudges(d[2]));

        // Signing out with no status nudges nobody.
        Assert.Equal(HttpStatusCode.NoContent, (await d[1].Client.PostAsync("/api/account/logout", null)).StatusCode);
        Assert.Equal(2, Nudges(d[1]));
    }

    [Fact]
    public async Task Only_a_change_of_visible_state_is_nudged()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 1);
        var me = d[0];

        await HeartbeatAsync(me, "active");         // Offline to Online
        Assert.Equal(1, Nudges(me));
        await HeartbeatAsync(me, "active");         // still Online
        await HeartbeatAsync(me, "away");           // still Online: the active one is recent
        Assert.Equal(1, Nudges(me));

        _api.Time.Advance(ChatPresence.OnlineFor);  // Away by the clock: not nudged
        Assert.Equal(1, Nudges(me));
        await HeartbeatAsync(me, "away");           // already Away
        Assert.Equal(1, Nudges(me));
        await HeartbeatAsync(me, "active");         // Away to Online
        Assert.Equal(2, Nudges(me));

        await ClearAsync(me);                       // Online to Offline
        Assert.Equal(3, Nudges(me));
        await ClearAsync(me);                       // already Offline
        Assert.Equal(3, Nudges(me));

        await HeartbeatAsync(me, "away");           // Offline to Away
        Assert.Equal(4, Nudges(me));
        _api.Time.Advance(ChatPresence.Life);       // expiry: not nudged
        Assert.Equal(4, Nudges(me));
        await HeartbeatAsync(me, "active");         // Offline to Online
        Assert.Equal(5, Nudges(me));
        Assert.All(_nudges.Entries, n => Assert.Equal(d.TenantId, n.TenantId));
    }

    [Theory]
    [InlineData(BrokenRedis.Timeout)]
    [InlineData(BrokenRedis.Connection)]
    public async Task Presence_survives_a_redis_failure_as_offline(string failure)
    {
        var nudges = new RecordingChatNudges();
        await using var api = new ApiFactory(_platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IChatNudges>(nudges);
                services.AddSingleton(sp => new ChatPresence(
                    BrokenRedis.Create(failure), sp.GetRequiredService<RedisKeys>(), sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILogger<ChatPresence>>()));
            },
        };
        var d = await ChatTestUsers.CreateDealershipAsync(api, Sql, 2, 0);

        await HeartbeatAsync(d[1], "active");
        await HeartbeatAsync(d[1], "away");
        Assert.Equal("Offline", await StatusAsync(d[0], d[1]));
        await JsonAsync(await d[0].Client.GetAsync("/api/chat/summary"));
        await ClearAsync(d[1]);
        Assert.Equal(HttpStatusCode.NoContent, (await d[1].Client.PostAsync("/api/account/logout", null)).StatusCode);

        Assert.DoesNotContain(nudges.Entries, n => n.Kind == "presence");
        Assert.Contains(api.Logs.Entries, e => e.AllText.Contains("reads as Offline", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Heartbeat_state_must_be_active_or_away()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 1);
        foreach (var state in new[] { null, "", "online", "busy" })
        {
            var problem = await JsonAsync(await PutPresenceAsync(d[0], state), HttpStatusCode.BadRequest);
            Assert.Equal(ValidationType, problem.GetProperty("type").GetString());
            Assert.True(problem.GetProperty("errors").TryGetProperty("state", out _));
        }
        await HeartbeatAsync(d[0], "Active");
        Assert.Equal(1, Nudges(d[0]));
    }

    [Fact]
    public async Task Heartbeats_are_limited_to_30_a_minute()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2);
        for (var i = 0; i < ChatRateLimit.PresenceLimit; i++)
            await HeartbeatAsync(d[1], "active");
        var refused = await PutPresenceAsync(d[1], "away");
        var problem = await JsonAsync(refused, HttpStatusCode.TooManyRequests);
        Assert.Equal(RateLimitedType, problem.GetProperty("type").GetString());
        Assert.NotNull(refused.Headers.RetryAfter);

        // Sign-out is never limited; a colleague has a bucket of their own.
        await ClearAsync(d[1]);
        await HeartbeatAsync(d[0], "active");
    }

    [Fact]
    public async Task The_status_key_belongs_to_the_dealership()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 1);
        await HeartbeatAsync(d[0], "active");

        var keys = _api.Services.GetRequiredService<RedisKeys>();
        var redis = _api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        Assert.True(await redis.KeyExistsAsync(keys.Tenant(d.TenantId, $"chat:presence:{d[0].UserId:N}")));

        // The same user id read in another dealership's key space has no status.
        var presence = _api.Services.GetRequiredService<ChatPresence>();
        Assert.Equal(ChatStatus.Online, (await presence.GetAsync(d.TenantId, [d[0].UserId], default))[d[0].UserId]);
        Assert.Equal(ChatStatus.Offline, (await presence.GetAsync(Guid.NewGuid(), [d[0].UserId], default))[d[0].UserId]);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("hangs")]
    public async Task Sign_out_never_waits_on_a_failing_status_clear(string failure)
    {
        // The account resolver fails (as with an empty cache, Redis down and SQL unreachable) or never answers; sign-out stops waiting after
        // the clear's timeout (a few milliseconds here) and signs out all the same.
        var nudges = new RecordingChatNudges();
        // Armed only after sign-in: the sign-in flow itself signs out once (after enrolling the authenticator).
        var armed = false;
        var hang = new TaskCompletionSource<ResolvedIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, CancellationToken, Task<ResolvedIdentity?>> resolve = (_, _) => !Volatile.Read(ref armed)
            ? Task.FromResult<ResolvedIdentity?>(null)
            : failure == "throws" ? throw new InvalidOperationException("test: SQL unreachable") : hang.Task;
        await using var api = new ApiFactory(_platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IChatNudges>(nudges);
                services.AddSingleton(sp => new ChatSignOut(
                    resolve, sp.GetRequiredService<ChatPresence>(), nudges, sp.GetRequiredService<ILoggerFactory>(), TimeSpan.FromMilliseconds(50)));
            },
        };
        try
        {
            var d = await ChatTestUsers.CreateDealershipAsync(api, Sql, 2);
            await HeartbeatAsync(d[1], "active");
            Volatile.Write(ref armed, true);

            var logout = await d[1].Client.PostAsync("/api/account/logout", null).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await d[1].Client.GetAsync("/api/me")).StatusCode);

            // Nothing was cleared and nobody nudged; the failure was logged by type.
            Assert.Equal("Online", await StatusAsync(d[0], d[1]));
            Assert.Equal(1, nudges.Entries.Count(n => n.Kind == "presence"));
            var type = failure == "throws" ? nameof(InvalidOperationException) : nameof(TimeoutException);
            Assert.Contains(api.Logs.Entries, e => e.AllText.Contains($"Chat status not cleared at sign-out ({type})", StringComparison.Ordinal));
        }
        finally
        {
            hang.TrySetResult(null);
        }
    }

    [Fact]
    public async Task A_stamp_from_a_clock_far_ahead_lasts_until_the_next_heartbeat()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2);
        var keys = _api.Services.GetRequiredService<RedisKeys>();
        var redis = _api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var key = keys.Tenant(d.TenantId, $"chat:presence:{d[1].UserId:N}");
        // A host an hour ahead wrote an active heartbeat.
        var far = (_api.Time.GetUtcNow() + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await redis.StringSetAsync(key, $"{far}|{far}", ChatPresence.GarbageAfter);
        Assert.Equal("Online", await StatusAsync(d[0], d[1]));

        // The next heartbeat (this host's clock) replaces the future stamps, so they no longer keep the user Online.
        await HeartbeatAsync(d[1], "away");
        var stored = ((string?)await redis.StringGetAsync(key))!.Split('|').Select(long.Parse).ToArray();
        var limit = (_api.Time.GetUtcNow() + ChatPresence.FutureSlack).ToUnixTimeMilliseconds();
        Assert.All(stored, stamp => Assert.True(stamp <= limit, $"stamp {stamp} is past {limit}"));
        _api.Time.Advance(ChatPresence.OnlineFor);
        Assert.Equal("Away", await StatusAsync(d[0], d[1]));
        _api.Time.Advance(ChatPresence.Life - ChatPresence.OnlineFor);
        Assert.Equal("Offline", await StatusAsync(d[0], d[1]));
    }
}
