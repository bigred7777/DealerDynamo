using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// Plan 5 Task 10: what a dealer is told about a stored error (an onboarding step's or a provider connection's <c>LastError</c>): a reason code
/// and a fixed, cleaned message per code, never the stored text. Only the codes listed here are passed through; anything else (a platform-side
/// code naming the parent account, DNS zone or webhook settings, a numeric provider code, or free text that may carry provider output or
/// platform ids) becomes <see cref="Generic"/> with a generic message.
/// </summary>
public static class DealerReasonCodes
{
    /// <summary>The code shown for any stored error not listed here.</summary>
    public const string Generic = "provider-error";

    private const string GenericMessage = "Something went wrong at this step. DealerDynamo support can see the details and will follow up.";

    private static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Verifying a dealer's own keys (Task 7).
        [ProviderKeyVerifier.TwilioAuthFailed] = "Twilio did not accept these credentials. Enter the current auth token of your Twilio account.",
        [ProviderKeyVerifier.TwilioAccountNotActive] = "Your Twilio account is not active. Reactivate it with Twilio, then enter the keys again.",
        [ProviderKeyVerifier.TwilioAccountMismatch] = "These keys belong to a different Twilio account than the one on file.",
        [ProviderKeyVerifier.TwilioKeyScopeMissing] = "The Twilio API key cannot read the account's phone numbers. Use a Standard API key.",
        [ProviderKeyVerifier.SendGridAuthFailed] = "SendGrid did not accept this API key.",
        [ProviderKeyVerifier.SendGridScopeMissing] = "The SendGrid API key is missing a required permission. Create a key with the documented permissions.",
        [ProviderKeyVerifier.Unreachable] = "The provider could not be reached to check the keys. Try again in a few minutes.",
        [ProviderConnectionService.AccountChanged] = "These keys belong to another provider account than the connected one. Contact DealerDynamo support to change accounts.",
        // Provisioning and onboarding progress.
        [TwilioProvisioning.OutcomeUnknown] = "We are confirming the result of this step with the provider.",
        [TwilioProvisioning.ProviderUnavailableCode] = "The provider is temporarily unavailable. This step will be retried.",
        [OnboardingReconcilerJobHandler.TestSendPending] = "The test message has been sent; we are waiting for its delivery result.",
        [WebhookPromotion.PendingCode] = "Your account's message notifications are being switched over. No action is needed.",
        ["number-already-assigned"] = "That phone number is already in use. Contact DealerDynamo support.",
        // Adopting the dealer's own account (Tasks 8 and 9).
        [TwilioAdoption.KeysNotVerified] = "Your provider keys have not been verified yet. Enter them on the Messaging providers page first.",
        [TwilioAdoption.ConnectionMissing] = "Your provider account is not connected yet.",
        [TwilioAdoption.ServiceNotFound] = "The messaging service was not found in your Twilio account.",
        [TwilioAdoption.CampaignNotApproved] = "The messaging service's campaign is not approved yet.",
        [TwilioAdoption.NoNumbers] = "The messaging service has no phone numbers.",
        [TwilioAdoption.NumberNotInService] = "That phone number is not in the messaging service.",
        [TwilioAdoption.NumberOfAnotherRooftop] = "That phone number is already used by another of your stores.",
        [TwilioAdoption.WebhooksChanged] = "The messaging service's webhook settings were changed outside DealerDynamo.",
        [TwilioAdoption.AdoptedServiceMissing] = "The messaging service can no longer be found in your Twilio account.",
        [TwilioAdoption.ForbiddenCode] = "Twilio refused a request made with your API key. Check the key's permissions.",
        [SendGridAdoption.ForbiddenCode] = "SendGrid refused a request made with your API key. Check the key's permissions.",
        [SendGridAdoption.NotConnected] = "Your SendGrid account is not connected yet.",
        [SendGridAdoption.WebhookLimitReached] = "Your SendGrid account has reached its limit of event webhooks.",
        // The dealer's own sending domain.
        [SendGridProvisioning.DomainNotVerified] = "Your domain's DNS records are not verified yet. Publish them, then check again.",
        [SendGridProvisioning.DmarcMissing] = "Your domain has no DMARC record. Publish one, then check again.",
        [SendGridProvisioning.DmarcUnavailable] = "Your domain's DMARC record could not be checked. This will be retried.",
        [SendGridProvisioning.OwnDomainRequired] = "Your own email account sends only from your own domain: verify a domain first.",
    };

    /// <summary>The code and fixed message for a stored error; (null, null) when there is none.</summary>
    public static (string? Code, string? Message) Describe(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return (null, null);
        var code = stored.Trim();
        return Messages.TryGetValue(code, out var message) ? (code, message) : (Generic, GenericMessage);
    }

    /// <summary>A short code (lower-case letters, digits and hyphens), as the services' reason codes are; never provider text.</summary>
    public static bool IsReasonCode(string message) =>
        message.Length is > 0 and <= 64 && message.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}
