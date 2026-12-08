using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// A provider connection's credentials (Plan 4 Task 5, spec 7.3): for Twilio the subaccount <see cref="TwilioAuthToken"/> (always: Twilio
/// signs webhooks with it) and optionally an API key pair for sending; for SendGrid the subuser's <see cref="SendGridApiKey"/>. Stored only
/// as the encrypted JSON of this record in <c>integration.ProviderConnectionSecret</c>; written by
/// <see cref="ProviderConnectionService.PutSecretAsync(DealerPlatform.Data.PlatformDbContext, Guid, Guid, ProviderCredentials, string, CancellationToken)"/>
/// and read only through <see cref="ConnectionSecretReader"/>. Never returned by an API, audited or logged.
/// <para>
/// <see cref="ToString"/> prints only which members are set (<c>&lt;set&gt;</c>), never a value, so a credential that reaches a log
/// message or an exception by accident discloses nothing. Equality still compares the values (records), which is what rotation checks need.
/// </para>
/// </summary>
public sealed record ProviderCredentials(string? TwilioAuthToken, string? TwilioApiKeySid, string? TwilioApiKeySecret, string? SendGridApiKey)
{
    /// <summary>The stored form: camelCase JSON, null members omitted. Only the encryptor and the reader see it.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal string ToJson() => JsonSerializer.Serialize(this, Json);

    internal static ProviderCredentials FromJson(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<ProviderCredentials>(utf8, Json) ?? throw new JsonException("The stored credentials are empty.");

    private bool PrintMembers(StringBuilder builder)
    {
        Append(builder, nameof(TwilioAuthToken), TwilioAuthToken, first: true);
        Append(builder, nameof(TwilioApiKeySid), TwilioApiKeySid);
        Append(builder, nameof(TwilioApiKeySecret), TwilioApiKeySecret);
        Append(builder, nameof(SendGridApiKey), SendGridApiKey);
        return true;
    }

    private static void Append(StringBuilder builder, string name, string? value, bool first = false)
    {
        if (!first)
            builder.Append(", ");
        builder.Append(name).Append(" = ").Append(value is null ? "null" : "<set>");
    }
}
