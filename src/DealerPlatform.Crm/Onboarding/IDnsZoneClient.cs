namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// The platform's DNS zone for the shared email parent domain (Plan 4 Task 13, spec 7.8): the one place DealerDynamo writes DNS records, so
/// each dealer group's SendGrid domain authentication (the SPF/DKIM CNAMEs of <c>{tenantSlug}.{parent}</c>) is published automatically.
/// Azure DNS is the first implementation (<see cref="AzureDnsZoneClient"/>); tests use a fake. Names are relative to <see cref="ZoneName"/>
/// (<c>em123.acme</c> in zone <c>send.example.com</c>). Both writes are idempotent: an upsert sets the record set to exactly one CNAME with a
/// fixed TTL whatever was there, and deleting a record that is not there succeeds. A failure throws <see cref="DnsZoneException"/>, whose
/// message carries a reason code only (never a provider message). The caller (SendGrid provisioning) decides which names may be written:
/// only names under the tenant's own subdomain, never another dealer's or the apex.
/// </summary>
public interface IDnsZoneClient
{
    /// <summary>The zone's own name (lower case, no trailing dot), e.g. <c>send.example.com</c>.</summary>
    string ZoneName { get; }

    /// <summary>Creates or replaces the CNAME record set <paramref name="relativeName"/> so it points at <paramref name="target"/>.</summary>
    Task UpsertCnameAsync(string relativeName, string target, CancellationToken ct);

    /// <summary>Deletes the CNAME record set <paramref name="relativeName"/>; one that does not exist is success.</summary>
    Task DeleteRecordAsync(string relativeName, CancellationToken ct);
}

/// <summary>A DNS zone write failed. <see cref="Code"/> is a short reason code (<c>dns-unavailable</c>, <c>dns-http-403</c>...).</summary>
public sealed class DnsZoneException(string code, Exception? inner = null) : Exception($"The DNS zone write failed ({code}).", inner)
{
    public string Code { get; } = code;
}
