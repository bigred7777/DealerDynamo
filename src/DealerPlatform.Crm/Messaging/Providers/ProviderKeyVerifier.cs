using System.Globalization;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>The outcome of <see cref="ProviderKeyVerifier.VerifyAsync"/>. Never carries a credential or provider text.</summary>
public abstract record KeyVerification
{
    private KeyVerification() { }

    /// <summary>
    /// The provider accepted the credentials. <see cref="AccountRef"/> identifies the account they belong to (Twilio: the account SID; SendGrid:
    /// the account's numeric <c>user_id</c>); it is not a secret.
    /// </summary>
    public sealed record Ok(string AccountRef) : KeyVerification;

    /// <summary>Not accepted (or not checkable): <see cref="ReasonCode"/> is a short code, fit for <c>LastError</c> and a response.</summary>
    public sealed record Rejected(string ReasonCode) : KeyVerification;
}

/// <summary>
/// Plan 5 Task 7: checks a dealer's own provider credentials with the provider before they are stored (one job: credentials in, Ok or a reason
/// code out). Uses the typed provisioning clients (<see cref="TwilioProvisioningClient"/>, <see cref="SendGridProvisioningClient"/>): fixed base
/// URLs, 30 s timeout, no request logging, a GET retried once when the provider provably did not answer. Never logs, and never returns or
/// throws anything that contains a credential: provider bodies are parsed for the few members read here and dropped.
/// <list type="bullet">
/// <item><b>Twilio</b>: <c>GET /2010-04-01/Accounts/{accountSid}.json</c> (the connection config's <c>accountSid</c>) with the account SID and the
/// supplied auth token: the answer must be the account itself (<c>sid</c> = <c>accountSid</c>, else <see cref="TwilioAccountMismatch"/>) and
/// <c>status</c> <c>active</c>. When an API key pair is supplied, <c>GET /2010-04-01/Accounts/{accountSid}/IncomingPhoneNumbers.json?PageSize=1</c>
/// with the key SID and secret (<see cref="KeyPairCheckPath"/>: Standard keys may not read Accounts or Keys). Final review B6: then
/// <c>GET https://messaging.twilio.com/v1/Services?PageSize=1</c> (<see cref="MessagingCheckPath"/>) with the credentials API calls will use
/// (the key pair when supplied, else the account SID and token): 401/404 <c>twilio-auth-failed</c>, 403 <c>twilio-key-scope-missing</c>.
/// Permission to send cannot be checked by a read.</item>
/// <item><b>SendGrid</b>: <c>GET /v3/scopes</c> with the key must list every scope of <see cref="SendGridRequiredScopes"/>; then
/// <c>GET /v3/user/username</c> names the account (<c>user_id</c>, the account reference).</item>
/// </list>
/// Reason codes: <c>twilio-auth-failed</c> (401; for the key pair also 404), <c>twilio-account-not-active</c>, <c>twilio-account-mismatch</c>,
/// <c>twilio-key-scope-missing</c> (403 on the key pair or Messaging API check), <c>twilio-http-{status}</c>,
/// <c>sendgrid-auth-failed</c> (401/403), <c>sendgrid-scope-missing</c>, <c>sendgrid-http-{status}</c>, and <c>provider-unreachable</c> (no
/// answer, 429, 5xx, or a reply that is not what the API documents). A singleton.
/// </summary>
public sealed class ProviderKeyVerifier(TwilioProvisioningClient twilio, SendGridProvisioningClient sendGrid)
{
    public const string Unreachable = "provider-unreachable";
    public const string TwilioAuthFailed = "twilio-auth-failed";
    public const string TwilioAccountNotActive = "twilio-account-not-active";
    public const string TwilioAccountMismatch = "twilio-account-mismatch";

    /// <summary>Fix round 1: Twilio refused the API key pair with 403 on the account-scoped check (a Restricted key without the permission).</summary>
    public const string TwilioKeyScopeMissing = "twilio-key-scope-missing";
    public const string SendGridAuthFailed = "sendgrid-auth-failed";
    public const string SendGridScopeMissing = "sendgrid-scope-missing";

    /// <summary>
    /// The scopes a dealer's SendGrid key must carry, one per call the platform makes in the dealer's account, so a key that lacks one is refused
    /// up front (<see cref="SendGridScopeMissing"/>) rather than failing later:
    /// <list type="bullet">
    /// <item><c>mail.send</c>: sending.</item>
    /// <item><c>user.username.read</c>: <c>GET /v3/user/username</c>, the only call that names the account the key belongs to.</item>
    /// <item>Plan 5 Task 9, the signed event webhook (<see cref="SendGrid.SendGridAdoption"/> and the reconciler):
    /// <c>user.webhooks.event.settings.read</c> (list and read the webhooks and their signing key) and <c>.update</c> (its URL, events and
    /// signing).</item>
    /// <item>Plan 5 Task 9, the dealer's own domain: <c>whitelabel.read</c> (look up), <c>whitelabel.create</c> (authenticate) and
    /// <c>whitelabel.update</c> (validate).</item>
    /// <item>Plan 5 Task 9, bounce clear and suppression sync: <c>suppression.bounces.delete</c>.</item>
    /// </list>
    /// Fix round 1: only names on SendGrid's published API-key permission list. Two operations have no scope there and are not required up front:
    /// adding an event webhook beside the dealer's (a 403 is <see cref="SendGrid.SendGridAdoption.WebhookCreateForbidden"/>) and deleting a
    /// global unsubscribe (a 403 is <see cref="SendGrid.SendGridSuppressionSync.SuppressionForbidden"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> SendGridRequiredScopes =
    [
        "mail.send", "user.username.read",
        "user.webhooks.event.settings.read", "user.webhooks.event.settings.update",
        "whitelabel.read", "whitelabel.create", "whitelabel.update",
        "suppression.bounces.delete",
    ];

    /// <summary>The longest account reference accepted from a provider.</summary>
    public const int MaxAccountRefLength = 64;

    /// <summary>
    /// Verifies <paramref name="credentials"/> for <paramref name="provider"/>; <paramref name="config"/> is the connection's non-secret config
    /// (Twilio: <c>accountSid</c>). The credentials are expected to have passed <see cref="ProviderConnectionService.ValidateCredentials"/>.
    /// </summary>
    public Task<KeyVerification> VerifyAsync(ProviderKind provider, JsonElement config, ProviderCredentials credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        // Real provider credentials are printable ASCII. Anything else is refused here, before it reaches an HTTP header (where the client would
        // fail with an exception of its own): the provider would refuse it anyway.
        if (!AllPrintableAscii(credentials))
            return Task.FromResult<KeyVerification>(new KeyVerification.Rejected(provider == ProviderKind.SendGrid ? SendGridAuthFailed : TwilioAuthFailed));
        return provider switch
        {
            ProviderKind.Twilio => VerifyTwilioAsync(config, credentials, ct),
            ProviderKind.SendGrid => VerifySendGridAsync(credentials, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Only Twilio and SendGrid keys are verified."),
        };
    }

    /// <summary>The Twilio account SID of a dealer-owned connection's config, when it is a plausible SID (letters and digits, 2-64), else null.</summary>
    public static string? TwilioAccountSid(JsonElement config)
    {
        var sid = TwilioProvisioningClient.Text(config, "accountSid");
        return sid is { Length: >= 2 and <= MaxAccountRefLength } && sid.All(char.IsAsciiLetterOrDigit) ? sid : null;
    }

    private static bool AllPrintableAscii(ProviderCredentials c) =>
        new[] { c.TwilioAuthToken, c.TwilioApiKeySid, c.TwilioApiKeySecret, c.SendGridApiKey }
            .All(v => v is null || v.All(ch => ch is >= '!' and <= '~'));

    private async Task<KeyVerification> VerifyTwilioAsync(JsonElement config, ProviderCredentials credentials, CancellationToken ct)
    {
        if (TwilioAccountSid(config) is not { } accountSid)
            throw new InvalidOperationException("The connection's config has no valid accountSid.");
        if (string.IsNullOrEmpty(credentials.TwilioAuthToken))
            throw new ArgumentException("A Twilio auth token is required.", nameof(credentials));

        var path = $"/2010-04-01/Accounts/{Uri.EscapeDataString(accountSid)}.json";
        if (TwilioAccount(await twilio.GetAsync(TwilioApiHost.Api, new TwilioAuth(accountSid, credentials.TwilioAuthToken), path, ct), accountSid) is { } refused)
            return refused;
        // Fix round 1 (review I1): a Standard API key (Twilio's recommended kind) may not read the Accounts or Keys resources (401, 20003), so the
        // key pair is checked on an account-scoped resource under the same account SID path, which a key of another account cannot read. The
        // listed numbers are neither parsed nor kept; an empty list is success.
        if (credentials.TwilioApiKeySid is { Length: > 0 } keySid && credentials.TwilioApiKeySecret is { Length: > 0 } keySecret
            && TwilioKeyPair(await twilio.GetAsync(TwilioApiHost.Api, new TwilioAuth(keySid, keySecret), KeyPairCheckPath(accountSid), ct)) is { } keyRefused)
            return keyRefused;
        // Final review B6: the Messaging API too, with the credentials API calls will use (the key pair when supplied, else the token), so a
        // Restricted key without the Messaging permission is refused here rather than failing at adoption. Sending cannot be checked by a read.
        var apiAuth = credentials.TwilioApiKeySid is { Length: > 0 } sid && credentials.TwilioApiKeySecret is { Length: > 0 } secret
            ? new TwilioAuth(sid, secret)
            : new TwilioAuth(accountSid, credentials.TwilioAuthToken);
        if (TwilioKeyPair(await twilio.GetAsync(TwilioApiHost.Messaging, apiAuth, MessagingCheckPath, ct)) is { } messagingRefused)
            return messagingRefused;
        return new KeyVerification.Ok(accountSid);
    }

    /// <summary>Final review B6: the Messaging API read every Twilio verification ends with (the account's messaging services, one per page).</summary>
    public const string MessagingCheckPath = "/v1/Services?PageSize=1";

    /// <summary>The resource the API key pair is checked on: the account's incoming phone numbers, one per page.</summary>
    public static string KeyPairCheckPath(string accountSid) => $"/2010-04-01/Accounts/{Uri.EscapeDataString(accountSid)}/IncomingPhoneNumbers.json?PageSize=1";

    /// <summary>
    /// Null when the key pair (or, for the Messaging API read, the credentials API calls use) could read the resource. 401 (Twilio's answer for a
    /// wrong key, a key of another account, and a Restricted key without the permission alike) or 404 → <see cref="TwilioAuthFailed"/>; 403 →
    /// <see cref="TwilioKeyScopeMissing"/>; 429, 5xx or no answer → <see cref="Unreachable"/>.
    /// </summary>
    private static KeyVerification.Rejected? TwilioKeyPair(TwilioCallResult result) => result switch
    {
        TwilioCallResult.Ok => null,
        TwilioCallResult.AuthFailed or TwilioCallResult.NotFound => new(TwilioAuthFailed),
        TwilioCallResult.Rejected { Status: 403 } => new(TwilioKeyScopeMissing),
        TwilioCallResult.Rejected rejected => new("twilio-http-" + rejected.Status.ToString(CultureInfo.InvariantCulture)),
        _ => new(Unreachable),
    };

    /// <summary>Null when the answer is the active account <paramref name="accountSid"/>, else the refusal.</summary>
    private static KeyVerification.Rejected? TwilioAccount(TwilioCallResult result, string accountSid) => result switch
    {
        TwilioCallResult.Ok ok when TwilioProvisioningClient.Text(ok.Body, "sid") is null => new(Unreachable),
        TwilioCallResult.Ok ok when !string.Equals(TwilioProvisioningClient.Text(ok.Body, "sid"), accountSid, StringComparison.Ordinal) => new(TwilioAccountMismatch),
        TwilioCallResult.Ok ok when TwilioProvisioningClient.Text(ok.Body, "status") != "active" => new(TwilioAccountNotActive),
        TwilioCallResult.Ok => null,
        TwilioCallResult.AuthFailed => new(TwilioAuthFailed),
        TwilioCallResult.NotFound => new("twilio-http-404"),
        TwilioCallResult.Rejected rejected => new("twilio-http-" + rejected.Status.ToString(CultureInfo.InvariantCulture)),
        _ => new(Unreachable),
    };

    private async Task<KeyVerification> VerifySendGridAsync(ProviderCredentials credentials, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(credentials.SendGridApiKey))
            throw new ArgumentException("A SendGrid API key is required.", nameof(credentials));
        var key = credentials.SendGridApiKey;

        var scopes = await sendGrid.GetAsync(key, null, "/v3/scopes", ct);
        if (SendGridFailure(scopes) is { } scopesFailed)
            return scopesFailed;
        var body = ((SendGridCallResult.Ok)scopes).Body;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("scopes", out var list) || list.ValueKind != JsonValueKind.Array)
            return new KeyVerification.Rejected(Unreachable);
        var granted = list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (!SendGridRequiredScopes.All(granted.Contains))
            return new KeyVerification.Rejected(SendGridScopeMissing);

        var user = await sendGrid.GetAsync(key, null, "/v3/user/username", ct);
        if (SendGridFailure(user) is { } userFailed)
            return userFailed;
        return SendGridProvisioningClient.Id(((SendGridCallResult.Ok)user).Body, "user_id") is { Length: > 0 and <= MaxAccountRefLength } userId
               && userId.All(char.IsAsciiDigit)
            ? new KeyVerification.Ok(userId)
            : new KeyVerification.Rejected(Unreachable);
    }

    /// <summary>Null for a 2xx, else the refusal.</summary>
    private static KeyVerification.Rejected? SendGridFailure(SendGridCallResult result) => result switch
    {
        SendGridCallResult.Ok => null,
        SendGridCallResult.AuthFailed => new(SendGridAuthFailed),
        SendGridCallResult.NotFound => new("sendgrid-http-404"),
        SendGridCallResult.Rejected rejected => new(SendGridProvisioningClient.ReasonCode(rejected)),
        _ => new(Unreachable),
    };
}
