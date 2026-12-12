using System.Globalization;
using DealerPlatform.Caching;
using StackExchange.Redis;

namespace DealerPlatform.Api.Chat;

/// <summary>What a heartbeat says (C5): the app is open and in use (<see cref="Active"/>), or open but idle or hidden (<see cref="Away"/>).</summary>
public enum ChatPresenceState
{
    Active,
    Away,
}

/// <summary>What colleagues see of a user (C5).</summary>
public enum ChatStatus
{
    Online,
    Away,
    Offline,
}

/// <summary>
/// Chat plan Task 3: status (presence) of dealership users, held in Redis only, one key per user of a dealership
/// (<c>t:{tenant}:chat:presence:{user}</c>). The value is <c>{lastHeartbeatMs}|{lastActiveMs}</c> (Unix milliseconds of the injected
/// <see cref="TimeProvider"/>, 0 for "never active"), so a test can move the clock; the Redis TTL (<see cref="GarbageAfter"/>) only collects
/// keys nobody renews and never decides a status. A status is computed when read:
/// <list type="bullet">
/// <item><see cref="ChatStatus.Online"/> while the last <c>active</c> heartbeat is under <see cref="OnlineFor"/> old;</item>
/// <item>else <see cref="ChatStatus.Away"/> while any heartbeat is under <see cref="Life"/> old;</item>
/// <item>else <see cref="ChatStatus.Offline"/>.</item>
/// </list>
/// An <c>away</c> heartbeat keeps the last <c>active</c> time, so two tabs or two devices of one user (one used, one hidden) do not flap.
/// Stamps never move backwards (a host with a slower clock cannot age an entry), except that a stamp more than <see cref="FutureSlack"/>
/// ahead of the writer's clock is replaced by it; an age below zero counts as zero.
/// Every write is one Lua script that returns the old and the new value, so "the visible status changed" is decided once even when two tabs
/// write at the same moment. Redis failure never fails a request: reads say Offline, writes report "no change". Logs carry the error type and
/// the dealership id only.
/// </summary>
public sealed partial class ChatPresence(IConnectionMultiplexer redis, RedisKeys keys, TimeProvider time, ILogger<ChatPresence> logger)
{
    /// <summary>How long an <c>active</c> heartbeat keeps a user Online: one 60 second heartbeat interval and some slack.</summary>
    public static readonly TimeSpan OnlineFor = TimeSpan.FromSeconds(75);

    /// <summary>How long any heartbeat keeps a user from Offline.</summary>
    public static readonly TimeSpan Life = TimeSpan.FromSeconds(150);

    /// <summary>
    /// How far ahead of the reader's clock a stamp may be and still count as written (hosts' clocks differ a little). A stamp later than that
    /// was written by a host whose clock runs ahead: it is taken as "now", and the next heartbeat replaces it, so it cannot outlive one
    /// heartbeat interval.
    /// </summary>
    public static readonly TimeSpan FutureSlack = TimeSpan.FromSeconds(5);

    /// <summary>The Redis TTL: garbage collection only, well past <see cref="Life"/> so Redis time never decides a status.</summary>
    public static readonly TimeSpan GarbageAfter = TimeSpan.FromMinutes(10);

    // KEYS[1] the user's key; ARGV[1] now (ms), ARGV[2] '1' for an active heartbeat, ARGV[3] the TTL (ms), ARGV[4] FutureSlack (ms).
    // A stored stamp later than now + slack (a host whose clock runs ahead wrote it) is taken as now; otherwise neither stamp moves
    // backwards, so two tabs served by hosts a little apart do not flap. Stamps are written as integers ('%.0f': exact for Unix ms).
    private const string SetScript = """
        local now = tonumber(ARGV[1])
        local limit = now + tonumber(ARGV[4])
        local function stamp(s)
          local n = tonumber(s)
          if not n then return nil end
          if n > limit then return now end
          return n
        end
        local old = redis.call('GET', KEYS[1])
        local seen = now
        local active = 0
        if ARGV[2] == '1' then active = now end
        if old then
          local bar = string.find(old, '|', 1, true)
          if bar then
            local oldSeen = stamp(string.sub(old, 1, bar - 1))
            local oldActive = stamp(string.sub(old, bar + 1))
            if oldSeen and oldSeen > seen then seen = oldSeen end
            if oldActive and oldActive > active then active = oldActive end
          end
        end
        local new = string.format('%.0f|%.0f', seen, active)
        redis.call('SET', KEYS[1], new, 'PX', ARGV[3])
        return {old or '', new}
        """;

    private const string ClearScript = """
        local old = redis.call('GET', KEYS[1])
        redis.call('DEL', KEYS[1])
        return old or ''
        """;

    private string Key(Guid tenantId, Guid userId) => keys.Tenant(tenantId, $"chat:presence:{userId:N}");

    /// <summary>Records a heartbeat. True when the status colleagues see changed (Offline to Online, Online to Away, ...).</summary>
    public async Task<bool> SetAsync(Guid tenantId, Guid userId, ChatPresenceState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = time.GetUtcNow();
        try
        {
            var result = (RedisResult[])(await redis.GetDatabase().ScriptEvaluateAsync(SetScript, [(RedisKey)Key(tenantId, userId)],
                [Ms(now), state == ChatPresenceState.Active ? "1" : "0", (long)GarbageAfter.TotalMilliseconds, (long)FutureSlack.TotalMilliseconds]))!;
            return StatusOf((string?)result[0], now) != StatusOf((string?)result[1], now);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, tenantId, e.GetType().Name);
            return false;
        }
    }

    /// <summary>Removes the user's status at once (sign-out). True when colleagues saw them as anything but Offline.</summary>
    public async Task<bool> ClearAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var old = (string?)await redis.GetDatabase().ScriptEvaluateAsync(ClearScript, [(RedisKey)Key(tenantId, userId)]);
            return StatusOf(old, time.GetUtcNow()) != ChatStatus.Offline;
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, tenantId, e.GetType().Name);
            return false;
        }
    }

    /// <summary>The status of each of <paramref name="userIds"/> (every id present in the answer), in one round trip; Offline when Redis fails.</summary>
    public async Task<IReadOnlyDictionary<Guid, ChatStatus>> GetAsync(Guid tenantId, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        ct.ThrowIfCancellationRequested();
        var ids = userIds.Distinct().ToArray();
        var answer = ids.ToDictionary(id => id, _ => ChatStatus.Offline);
        if (ids.Length == 0)
            return answer;
        try
        {
            // One MGET. If Redis ever runs in cluster mode this fails (CROSSSLOT: the keys carry no hash tag); a pipelined batch of single
            // GETs would then be the cluster-safe equivalent, still one round trip.
            var values = await redis.GetDatabase().StringGetAsync([.. ids.Select(id => (RedisKey)Key(tenantId, id))]);
            var now = time.GetUtcNow();
            for (var i = 0; i < ids.Length; i++)
                answer[ids[i]] = StatusOf((string?)values[i], now);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, tenantId, e.GetType().Name);
        }
        return answer;
    }

    /// <summary>The status a stored value shows at <paramref name="now"/>; Offline for none or an unreadable one.</summary>
    internal static ChatStatus StatusOf(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(value))
            return ChatStatus.Offline;
        var bar = value.IndexOf('|', StringComparison.Ordinal);
        if (bar < 0
            || !long.TryParse(value.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var seen)
            || !long.TryParse(value.AsSpan(bar + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var active)
            || seen > MaxStampMs || active > MaxStampMs)
            return ChatStatus.Offline;
        if (active > 0 && Age(active, now) < OnlineFor)
            return ChatStatus.Online;
        return Age(seen, now) < Life ? ChatStatus.Away : ChatStatus.Offline;
    }

    private static readonly long MaxStampMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>
    /// The age of a stamp at <paramref name="now"/>: zero for a stamp up to <see cref="FutureSlack"/> ahead (clock difference), and zero too
    /// for one further ahead, which is taken as "now" (the write path replaces it on the next heartbeat).
    /// </summary>
    private static TimeSpan Age(long stampMs, DateTimeOffset now)
    {
        var age = now - DateTimeOffset.FromUnixTimeMilliseconds(stampMs);
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    private static string Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable ({ErrorType}); chat status of tenant {TenantId} reads as Offline")]
    private static partial void LogRedisDown(ILogger logger, Guid tenantId, string errorType);
}
