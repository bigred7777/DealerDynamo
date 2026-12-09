using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>Twilio's API regions (global constraint: a region is an enum with a fixed base URL, never a free URL).</summary>
public enum TwilioRegion { Us1, Ie1, Au1 }

/// <summary>
/// A Twilio connection's non-secret config (<c>integration.ProviderConnection.ConfigJson</c>, camelCase): the account, <c>messagingServiceSid</c>,
/// <c>region</c> (<see cref="TwilioRegion"/>, default Us1) and <c>providerHandlesStopReply</c> (default false; see
/// <see cref="ProviderConnectionContext.ProviderHandlesStopReply"/>). The account (<see cref="AccountSid"/>) is the platform subaccount
/// (<c>subaccountSid</c>) of a platform-owned connection, or (Plan 5 Task 8) the dealer's own account (<c>accountSid</c>) of a dealer-owned one;
/// each shape reads only its own member. SIDs must be ASCII letters and digits (they go into URL paths and form fields). <see cref="ToString"/>
/// prints the region only.
/// </summary>
public sealed record TwilioConnectionConfig(string AccountSid, string MessagingServiceSid, TwilioRegion Region)
{
    public const int MaxSidLength = 64;

    /// <summary>The config member naming the account of a connection of <paramref name="ownership"/>.</summary>
    public static string AccountMember(ConnectionOwnership ownership) => ownership == ConnectionOwnership.Dealer ? "accountSid" : "subaccountSid";

    /// <summary>
    /// The config, or null when a SID is missing or malformed or the region unknown, or (final review B7) for a dealer-owned connection when
    /// <c>verifiedAccountRef</c> is not <c>accountSid</c>.
    /// </summary>
    public static TwilioConnectionConfig? TryParse(JsonElement config, ConnectionOwnership ownership = ConnectionOwnership.Platform)
    {
        if (config.ValueKind != JsonValueKind.Object)
            return null;
        var account = Sid(config, AccountMember(ownership));
        var service = Sid(config, "messagingServiceSid");
        var region = TwilioRegion.Us1;
        if (config.TryGetProperty("region", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            var name = r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var match = Enum.GetNames<TwilioRegion>().FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                return null;
            region = Enum.Parse<TwilioRegion>(match);
        }

        // Final review B7: a dealer-owned connection's account must be the one its stored keys were verified for (set only by verification), so
        // a later config edit can never point the send path at another account.
        if (ownership == ConnectionOwnership.Dealer && account is not null
            && !(config.TryGetProperty("verifiedAccountRef", out var verified) && verified.ValueKind == JsonValueKind.String
                 && string.Equals(verified.GetString(), account, StringComparison.Ordinal)))
            return null;
        return account is null || service is null ? null : new TwilioConnectionConfig(account, service, region);
    }

    private static string? Sid(JsonElement config, string name) =>
        config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 and <= MaxSidLength } s
            && s.All(char.IsAsciiLetterOrDigit)
            ? s
            : null;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Region = ").Append(Region);
        return true;
    }
}

/// <summary>
/// The HTTP side of the Twilio adapter (Plan 4 Task 9). The adapters are keyed singletons, so this takes <see cref="IHttpClientFactory"/>
/// and asks for a named client per call: <see cref="SendClientName"/> (10 s timeout, global constraint; no retrying handler: a send POST is
/// never retried automatically) and <see cref="LookupClientName"/> (30 s; GETs, which the caller may retry). Base URLs are fixed per
/// <see cref="TwilioRegion"/>. Authentication is HTTP Basic: the connection's API key SID and secret when it has them, otherwise the
/// account SID (the subaccount, or a dealer-owned connection's own account) with its auth token. Never logs; never puts a credential anywhere but the Authorization header.
/// </summary>
public sealed class TwilioClient(IHttpClientFactory http)
{
    public const string SendClientName = "twilio-send";
    public const string LookupClientName = "twilio-lookup";

    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Twilio's REST base URL for <paramref name="region"/>.</summary>
    public static Uri BaseUri(TwilioRegion region) => region switch
    {
        TwilioRegion.Us1 => new Uri("https://api.twilio.com"),
        TwilioRegion.Ie1 => new Uri("https://api.dublin.ie1.twilio.com"),
        TwilioRegion.Au1 => new Uri("https://api.sydney.au1.twilio.com"),
        _ => throw new ArgumentOutOfRangeException(nameof(region), region, "Unknown Twilio region."),
    };

    /// <summary>The Messages list resource of the connection's account (relative).</summary>
    public static string MessagesPath(TwilioConnectionConfig config) => $"/2010-04-01/Accounts/{config.AccountSid}/Messages.json";

    /// <summary>POSTs <paramref name="form"/> to the account's Messages resource on the send client. The caller classifies the outcome.</summary>
    public Task<HttpResponseMessage> PostMessageAsync(
        TwilioConnectionConfig config, ProviderCredentials credentials, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri(config.Region), MessagesPath(config)))
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = Authorization(config, credentials);
        // T5: a fresh connection per send, so a stale pooled connection can never make the handler replay the POST.
        request.Headers.ConnectionClose = true;
        return http.CreateClient(SendClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    /// <summary>GETs <paramref name="pathAndQuery"/> (an absolute path on the region's host, e.g. a <c>next_page_uri</c>) on the lookup client.</summary>
    public Task<HttpResponseMessage> GetAsync(TwilioConnectionConfig config, ProviderCredentials credentials, string pathAndQuery, CancellationToken ct)
    {
        if (!pathAndQuery.StartsWith("/2010-04-01/Accounts/" + config.AccountSid + "/", StringComparison.Ordinal))
            throw new ArgumentException("Only the account's own resources are read.", nameof(pathAndQuery));
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri(config.Region), pathAndQuery));
        request.Headers.Authorization = Authorization(config, credentials);
        return http.CreateClient(LookupClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    private static AuthenticationHeaderValue Authorization(TwilioConnectionConfig config, ProviderCredentials credentials)
    {
        var (user, password) = credentials is { TwilioApiKeySid: { Length: > 0 } sid, TwilioApiKeySecret: { Length: > 0 } secret }
            ? (sid, secret)
            : (config.AccountSid, credentials.TwilioAuthToken ?? throw new InvalidOperationException("The connection has no Twilio auth token."));
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
    }
}
