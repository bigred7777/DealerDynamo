using System.Globalization;
using StackExchange.Redis;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// A Redis cache value that carries the time it was written. Freshness is decided with the injected <see cref="TimeProvider"/>
/// (so a test can advance it), not only by the Redis TTL; an entry from the future (clock skew) counts as stale.
/// </summary>
internal static class TimedCacheEntry
{
    public static string Encode(string payload, DateTimeOffset now) =>
        payload + "|" + now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    public static bool TryDecode(RedisValue value, DateTimeOffset now, TimeSpan lifetime, out string payload)
    {
        payload = "";
        if (!value.HasValue) return false;
        var text = (string)value!;
        var bar = text.LastIndexOf('|');
        if (bar < 0 || !long.TryParse(text.AsSpan(bar + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var written))
            return false;
        var age = now - DateTimeOffset.FromUnixTimeMilliseconds(written);
        if (age < TimeSpan.Zero || age >= lifetime) return false;
        payload = text[..bar];
        return true;
    }
}
