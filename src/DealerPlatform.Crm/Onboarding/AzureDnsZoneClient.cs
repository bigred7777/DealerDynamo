using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;
using Azure.ResourceManager.Dns;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// The Azure DNS settings (Plan 4 Task 13, spec 7.8): <c>AzureDns:SubscriptionId</c>, <c>AzureDns:ResourceGroup</c> and <c>AzureDns:ZoneName</c>,
/// from Key Vault or configuration (never the repo). Authentication is the host's managed identity (<see cref="DefaultAzureCredential"/>); no
/// secret is configured. <see cref="From"/> is null unless all three are set, and then no <see cref="IDnsZoneClient"/> is registered (the
/// provisioning actions that need one answer 503 <c>dns-not-configured</c>).
/// </summary>
public sealed record AzureDnsOptions(string SubscriptionId, string ResourceGroup, string ZoneName)
{
    public const string SubscriptionIdKey = "AzureDns:SubscriptionId";
    public const string ResourceGroupKey = "AzureDns:ResourceGroup";
    public const string ZoneNameKey = "AzureDns:ZoneName";

    /// <summary>The settings, or null while any is missing.</summary>
    public static AzureDnsOptions? From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var values = new[] { SubscriptionIdKey, ResourceGroupKey, ZoneNameKey }.Select(k => configuration[k]?.Trim()).ToArray();
        if (values.Any(string.IsNullOrEmpty))
            return null;
        return new AzureDnsOptions(values[0]!, values[1]!, values[2]!.TrimEnd('.').ToLowerInvariant());
    }
}

/// <summary>
/// <see cref="IDnsZoneClient"/> over the official Azure SDK (<c>Azure.ResourceManager.Dns</c>) with the host's managed identity. An upsert PUTs
/// the CNAME record set (<see cref="Ttl"/>, one target): idempotent. A delete treats 404 as success. Any SDK failure becomes a
/// <see cref="DnsZoneException"/> carrying <c>dns-http-{status}</c> or <c>dns-unavailable</c> only (never the service's message, which may echo
/// names). Never logs. A singleton; the ARM client is created on first use.
/// </summary>
public sealed class AzureDnsZoneClient(AzureDnsOptions options, TokenCredential? credential = null) : IDnsZoneClient
{
    /// <summary>The TTL of every record written (one hour).</summary>
    public const long Ttl = 3600;

    private readonly Lazy<ArmClient> _arm = new(() => new ArmClient(credential ?? new DefaultAzureCredential()));

    public string ZoneName => options.ZoneName;

    public async Task UpsertCnameAsync(string relativeName, string target, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var zone = _arm.Value.GetDnsZoneResource(DnsZoneResource.CreateResourceIdentifier(options.SubscriptionId, options.ResourceGroup, options.ZoneName));
        try
        {
            await zone.GetDnsCnameRecords().CreateOrUpdateAsync(WaitUntil.Completed, relativeName,
                new DnsCnameRecordData { TtlInSeconds = Ttl, Cname = target }, ifMatch: null, ifNoneMatch: null, ct);
        }
        catch (RequestFailedException e)
        {
            throw new DnsZoneException(e.Status > 0 ? "dns-http-" + e.Status : "dns-unavailable", e);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is AuthenticationFailedException or CredentialUnavailableException or HttpRequestException)
        {
            throw new DnsZoneException("dns-unavailable", e);
        }
    }

    public async Task DeleteRecordAsync(string relativeName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeName);
        var id = DnsCnameRecordResource.CreateResourceIdentifier(options.SubscriptionId, options.ResourceGroup, options.ZoneName, relativeName);
        try
        {
            await _arm.Value.GetDnsCnameRecordResource(id).DeleteAsync(WaitUntil.Completed, ifMatch: null, ct);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            // Already gone: success.
        }
        catch (RequestFailedException e)
        {
            throw new DnsZoneException(e.Status > 0 ? "dns-http-" + e.Status : "dns-unavailable", e);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is AuthenticationFailedException or CredentialUnavailableException or HttpRequestException)
        {
            throw new DnsZoneException("dns-unavailable", e);
        }
    }
}
