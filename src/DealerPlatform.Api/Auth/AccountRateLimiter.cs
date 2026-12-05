using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Auth;

public sealed class AccountRateLimitOptions
{
    public const string SectionName = "Account:RateLimit";

    /// <summary>Attempts per window per client IP, per account action.</summary>
    public int PerIpLimit { get; set; } = 10;

    /// <summary>Attempts per window per email address (or account, after the password step), per account action.</summary>
    public int PerAccountLimit { get; set; } = 10;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Limits the account endpoints per client IP and per email/account with Task 10's <see cref="IRateLimiter"/> (fails open, with a
/// warning, when Redis is down: lockout still applies). Emails are hashed before they become part of a Redis key.
/// </summary>
public sealed class AccountRateLimiter(IRateLimiter limiter, RedisKeys keys, IOptions<AccountRateLimitOptions> options)
{
    /// <summary>Counts one attempt; returns a 429 problem when either bucket is exhausted, otherwise null.</summary>
    public async Task<IResult?> HitAsync(HttpContext context, string action, string? account)
    {
        var o = options.Value;
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var refusals = new List<TimeSpan>(2);
        var byIp = await limiter.HitAsync(keys.Global($"rl:account:{action}:ip:{ip}"), o.PerIpLimit, o.Window, context.RequestAborted);
        if (!byIp.Allowed) refusals.Add(byIp.RetryAfter);
        if (account is not null)
        {
            var byAccount = await limiter.HitAsync(keys.Global($"rl:account:{action}:id:{Hash(account)}"), o.PerAccountLimit, o.Window, context.RequestAborted);
            if (!byAccount.Allowed) refusals.Add(byAccount.RetryAfter);
        }
        if (refusals.Count == 0)
            return null;

        var retry = refusals.Max();
        var seconds = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many attempts. Try again later.");
    }

    /// <summary>Case-insensitive for email addresses; never stored in the clear.</summary>
    private static string Hash(string account) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account.Trim().ToUpperInvariant())))[..32];
}
