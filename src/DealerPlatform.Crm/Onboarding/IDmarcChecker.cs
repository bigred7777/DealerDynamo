using DnsClient;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>The outcome of a DMARC lookup.</summary>
public enum DmarcStatus
{
    /// <summary>A <c>_dmarc.{domain}</c> TXT record with <c>v=DMARC1</c> and a <c>p=</c> tag exists.</summary>
    Present,

    /// <summary>The name does not exist, or no TXT record there is a usable DMARC record.</summary>
    Missing,

    /// <summary>The lookup failed (timeout, server failure): nothing is known.</summary>
    Unavailable,
}

/// <summary>
/// Plan 4 Task 13 fix round 1 (M1, spec 7.9: a dealer's own domain is allowed only after verified SPF/DKIM/<b>DMARC</b>): looks up the domain's
/// DMARC policy. SendGrid validates SPF and DKIM (the CNAMEs); DMARC is the dealer's own TXT record, checked here. Never logs the domain.
/// </summary>
public interface IDmarcChecker
{
    Task<DmarcStatus> CheckAsync(string domain, CancellationToken ct);
}

/// <summary>The DMARC record rule (pure): <c>v=DMARC1</c> as the first tag (RFC 7489 6.4) and a <c>p=</c> tag with a value.</summary>
public static class DmarcRecord
{
    public static bool IsValid(string? txt)
    {
        if (string.IsNullOrWhiteSpace(txt))
            return false;
        var tags = txt.Split(';').Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        if (tags.Count == 0 || !string.Equals(tags[0].Replace(" ", "", StringComparison.Ordinal), "v=DMARC1", StringComparison.OrdinalIgnoreCase))
            return false;
        return tags.Skip(1).Select(t => t.Split('=', 2)).Any(kv => kv.Length == 2 && kv[0].Trim().Equals("p", StringComparison.OrdinalIgnoreCase)
                                                                   && kv[1].Trim() is { Length: > 0 } v && v.ToLowerInvariant() is "none" or "quarantine" or "reject");
    }

    /// <summary>Whether exactly one of the TXT records at <c>_dmarc.{domain}</c> is a valid DMARC record (RFC 7489: more than one means none).</summary>
    public static bool AnyValid(IEnumerable<string> txtRecords) =>
        txtRecords.Where(t => t.TrimStart().StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase)).ToList() is [var only] && IsValid(only);
}

/// <summary><see cref="IDmarcChecker"/> over DnsClient (the host's resolvers; 5 s timeout, 2 retries; a GET-like read, so retrying is safe).</summary>
public sealed class DnsClientDmarcChecker : IDmarcChecker
{
    private readonly LookupClient _client = new(new LookupClientOptions { Timeout = TimeSpan.FromSeconds(5), Retries = 2, UseCache = false, ThrowDnsErrors = false });

    public async Task<DmarcStatus> CheckAsync(string domain, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        try
        {
            var response = await _client.QueryAsync("_dmarc." + domain.Trim().TrimEnd('.'), QueryType.TXT, QueryClass.IN, ct);
            if (response.HasError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain)
                return DmarcStatus.Unavailable;
            var records = response.Answers.TxtRecords().Select(r => string.Concat(r.Text));
            return DmarcRecord.AnyValid(records) ? DmarcStatus.Present : DmarcStatus.Missing;
        }
        catch (DnsResponseException)
        {
            return DmarcStatus.Unavailable;
        }
    }
}
