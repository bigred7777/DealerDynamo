using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Auth;

public sealed class AccountRateLimitOptions
{
    public const string SectionName = "Account:RateLimit";

    /// <summary>
    /// FAILED attempts per window per client IP, per account action (ruling R17). Successful attempts never count: a store's staff
    /// share one public IP. Behind a proxy this needs <c>Hosting:KnownProxies</c>/<c>Hosting:KnownNetworks</c>, or every client
    /// shares the proxy's bucket.
    /// </summary>
    public int PerIpFailureLimit { get; set; } = 100;

    /// <summary>Attempts (successful or not) per window per email address (or account, after the password step), per account action.</summary>
    public int PerAccountLimit { get; set; } = 10;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Limits the account endpoints with Task 10's <see cref="IRateLimiter"/> (fails open, with a warning, when Redis is down: lockout
/// still applies). Two buckets per action: per email/account, counting every attempt; and per client IP, counting only failed
/// attempts (the endpoint reports them with <see cref="RecordFailureAsync"/>) against a higher ceiling, so a brute force across many
/// addresses from one IP is stopped without locking out a store whose staff sign in from one IP (ruling R17). Emails are hashed
/// before they become part of a Redis key.
/// </summary>
public sealed class AccountRateLimiter(IRateLimiter limiter, RedisKeys keys, IOptions<AccountRateLimitOptions> options)
{
    /// <summary>
    /// Before an attempt: refuses (429 problem) when the client IP already has <see cref="AccountRateLimitOptions.PerIpFailureLimit"/>
    /// failures in the window (checked, not counted) or when the account bucket is exhausted (counted); otherwise null.
    /// </summary>
    public async Task<IResult?> HitAsync(HttpContext context, string action, string? account)
    {
        var o = options.Value;
        var refusals = new List<TimeSpan>(2);
        var byIp = await limiter.PeekAsync(IpKey(context, action), o.PerIpFailureLimit, context.RequestAborted);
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

    /// <summary>After a failed attempt: counts it against the client IP's failure bucket for <paramref name="action"/>.</summary>
    public async Task RecordFailureAsync(HttpContext context, string action)
    {
        var o = options.Value;
        // Not the request's token: an aborted request still failed, and its failure must count.
        await limiter.HitAsync(IpKey(context, action), o.PerIpFailureLimit, o.Window, CancellationToken.None);
    }

    private string IpKey(HttpContext context, string action) =>
        keys.Global($"rl:account:{action}:ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}");

    /// <summary>Case-insensitive for email addresses; never stored in the clear.</summary>
    private static string Hash(string account) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account.Trim().ToUpperInvariant())))[..32];
}
