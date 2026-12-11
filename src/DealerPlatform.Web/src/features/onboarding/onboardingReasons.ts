import { describeReason, type ReasonDescription } from "../../api/reasonCodes";
import type { Channel } from "./types";

/** A step error explained: what happened and what to do, plus the codes to give support. */
export interface StepErrorDescription extends ReasonDescription {
  /** The code as the server sent it, for support. */
  code: string;
  /** The provider's own error number, when the code carries one (`brand-failed:30794`, `twilio-21212`). */
  providerCode?: string;
}

/**
 * The onboarding codes the server records on a step (`lastError`) or sends as a refusal's `reasonCode` (or as a field error's
 * message), in plain words. `config/onboardingReasons.test.ts` reads the server's onboarding sources (texting and email) and fails
 * when one of their codes has no entry here or in the staff guide's table (`describeReason`). A few shared codes have their own email
 * words (`emailReasons`).
 */
const reasons: Readonly<Record<string, ReasonDescription>> = {
  // Running steps
  "provisioning-busy": {
    title: "Another setup step for this dealer is running right now.",
    remedy: "Wait a minute, then check the status shown here before you run anything again.",
  },
  "out-of-order": { title: "An earlier step is not done yet.", remedy: "Finish the earlier step first." },
  "onboarding-out-of-order": { title: "An earlier step is not done yet.", remedy: "Finish the earlier step first." },
  "onboarding-step-provisioned": {
    title: "This step is completed by DealerDynamo, not by hand.",
    remedy: "Run the step instead. Report it to engineering if you see this in normal use.",
  },
  "step-refused": {
    title: "The step's status could not be recorded.",
    remedy: "Refresh the page and check the status. Report it to engineering if it keeps happening.",
  },
  "rooftop-not-found": { title: "The store was not found for this dealer.", remedy: "Refresh the page. The store may have been removed." },
  "precondition-required": {
    title: "Someone else changed this after you opened it.",
    remedy: "Reload to see the current state, then try again.",
  },
  "precondition-failed": {
    title: "Someone else changed this after you opened it.",
    remedy: "Reload to see the current state, then try again.",
  },
  "secret-access-denied": {
    title: "The dealer's provider keys cannot be used while you are viewing as the dealer.",
    remedy: "End the view-as-dealer session and run the step as yourself.",
  },
  "twilio-parent-not-configured": {
    title: "DealerDynamo's own Twilio account is not set up on this system, so no Twilio step can run.",
    remedy: "Report it to engineering.",
  },
  "twilio-parent-auth-failed": {
    title: "Twilio did not accept DealerDynamo's own account keys.",
    remedy: "Report it to engineering. Nothing was created.",
  },
  "webhooks-base-url-not-configured": {
    title: "The address Twilio sends replies to is not set up on this system.",
    remedy: "Report it to engineering.",
  },
  "twilio-not-found": {
    title: "Something DealerDynamo created at Twilio for this dealer was not found.",
    remedy: "Run the step again. Report it to engineering if it keeps happening.",
  },
  "provider-object-missing": {
    title: "Something DealerDynamo registered at Twilio for this dealer no longer exists.",
    remedy: "Report it to engineering before running anything again.",
  },

  // Twilio account (subaccount)
  "subaccount-missing": { title: "The dealer's Twilio account has not been created yet.", remedy: "Run the Twilio account step first." },
  "subaccount-token-missing": {
    title: "The Twilio account's key is missing from its connection.",
    remedy: "Report it to engineering.",
  },
  "not-a-brand-unit": {
    title: "This store is not registered under its own tax ID.",
    remedy: "Save the store's own business details first, or use the group's registration.",
  },
  "connection-create-refused": { title: "The Twilio account's connection could not be recorded.", remedy: "Report it to engineering." },
  "connection-secret-refused": { title: "The Twilio account's key could not be stored.", remedy: "Report it to engineering." },
  "connection-active-exists": {
    title: "Another connection is already switched on for this dealer or store.",
    remedy: "Check the dealer's connections. Report it to engineering if you are unsure which one is right.",
  },
  "connection-activate-refused": { title: "The Twilio account's connection could not be switched on.", remedy: "Report it to engineering." },
  "connection-draft": {
    title: "A Twilio connection was created for this account but never switched on.",
    remedy: "Report it to engineering before running this step again.",
  },

  // Business details and registration
  "onboarding-profile-missing": { title: "No business details are saved yet.", remedy: "Save the business details first." },
  "profile-refused": { title: "The business details could not be saved.", remedy: "Check them and try again." },
  "business-profile-in-review": {
    title: "Twilio is reviewing the business details, so they cannot be changed now.",
    remedy: "Wait for Twilio's answer.",
  },
  "business-profile-approved": {
    title: "Twilio has already approved the business details, so they cannot be sent again.",
    remedy: "Changing approved details needs engineering.",
  },
  "business-profile-not-submitted": {
    title: "The business details have not been registered with Twilio yet.",
    remedy: "Run the Register business step first.",
  },
  "trust-hub-noncompliant": {
    title: "Twilio's check found the business details incomplete or inconsistent.",
    remedy: "Check the legal name, tax ID, address and contact against the official records, replace them, and run the step again.",
  },
  "trust-hub-rejected": {
    title: "Twilio rejected the business details.",
    remedy: "Check them against the official records, replace them, and run the step again.",
  },

  // Brand and campaign
  "brand-failed": {
    title: "The carriers' registry rejected the brand.",
    remedy: "Check the business details and company type, then run the step again. Give support the provider's code.",
  },
  "brand-not-registered": { title: "The brand has not been registered yet.", remedy: "Run the Register brand step first." },
  "brand-in-progress": {
    title: "The store's brand registration is under way, so it cannot be undone.",
    remedy: "Wait for the carriers' answer.",
  },
  "provider-objects-exist": {
    title: "Something has already been created at Twilio for this store's own registration, so it cannot be undone here.",
    remedy: "Report it to engineering.",
  },
  "onboarding-brand-registered": {
    title: "The store's brand is registered, so the store cannot go back to the group's registration.",
    remedy: "Report it to engineering if this needs to change.",
  },
  "onboarding-brand-submitted": {
    title: "Something has already been registered for this store, so it cannot go back to the group's registration here.",
    remedy: "Report it to engineering.",
  },
  "campaign-failed": {
    title: "The carriers rejected the campaign.",
    remedy: "Check the use case and sample messages, then run the step again. Give support the provider's code.",
  },
  "campaign-per-rooftop-not-supported": {
    title: "A separate campaign for one store is not supported yet.",
    remedy: "Register the store under its own tax ID instead, or use the group's campaign.",
  },
  "sample-must-name-brand": {
    title: "Every sample message must contain the business name exactly as registered.",
    remedy: "Add the registered business name to each sample message.",
  },
  "opt-in-must-describe-third-party": {
    title: "The opt-in wording must describe consent collected by the approved lead providers.",
    remedy: "Use the wording shown here, which includes them.",
  },
  "opt-in-must-not-describe-third-party": {
    title: "The opt-in wording mentions lead providers, but no lead provider is approved for this dealer.",
    remedy: "Use the wording shown here.",
  },
  "campaign-not-registered": { title: "The campaign has not been registered yet.", remedy: "Run the Campaign step first." },
  "campaign-not-attached": {
    title: "The campaign is not attached to the messaging service at Twilio.",
    remedy: "Run the step again. Report it to engineering if it keeps happening.",
  },

  // Messaging service
  "webhook-update-failed": {
    title: "Twilio did not accept the new reply address, so the old one is still in use.",
    remedy: "Run the step again within 7 days, or replies and opt-outs stop reaching the CRM.",
  },
  "webhook-promote-failed": {
    title: "The new reply address could not be switched on in time.",
    remedy: "Run the step again.",
  },
  "webhook-promote-pending": {
    title: "The new reply address is waiting to be switched on.",
    remedy: "Nothing to do: DealerDynamo finishes it within about 15 minutes.",
  },

  // Phone number
  "no-numbers-available": {
    title: "Twilio has no phone number available in that area code right now.",
    remedy: "Try another area code, or leave it empty for any local number.",
  },

  // Test text
  "test-send-no-customer": {
    title: "The number does not belong to a customer of this dealer.",
    remedy: "Use the number of a customer who has agreed to texts, for example a staff member added as a customer.",
  },
  "sms-no-optin": {
    title: "The customer with this number has not agreed to receive texts.",
    remedy: "Use the number of a customer who has agreed to texts.",
  },
  "sms-requires-written-consent": {
    title: "This customer needs written consent before they can be texted.",
    remedy: "Use the number of a customer who has given written consent.",
  },
  "sms-consent-third-party": {
    title: "This customer's consent came from a lead provider that is not approved.",
    remedy: "Use the number of a customer who agreed to texts directly.",
  },
  "possible-revocation-pending": {
    title: "This customer may have asked to stop texts, and staff have not decided yet.",
    remedy: "Use another customer's number.",
  },
  "quiet-hours": {
    title: "It is outside the store's sending hours, so the test text was not sent.",
    remedy: "Try again during the store's sending hours.",
  },
  "quiet-hours-no-common-window": {
    title: "The store's sending hours and the customer's leave no time to send.",
    remedy: "Check the store's sending hours in Settings.",
  },
  "unsupported-channel": { title: "This channel cannot be used for this customer.", remedy: "Report it to engineering." },
  "email-opted-out": { title: "This customer has opted out of email.", remedy: "Use another customer's address." },
  "no-sender-address": {
    title: "The store has no number to send from yet.",
    remedy: "Finish the Phone number step first.",
  },
  "test-send-refused": { title: "The test could not be queued.", remedy: "Try again. Report it to engineering if it keeps happening." },
  "test-send-pending": {
    title: "A new test text is on its way.",
    remedy: "Nothing to do. The result shows here once it is reported.",
  },
  "test-send-failed": {
    title: "The test text was not delivered.",
    remedy: "Check the number and that the phone can receive texts, then send another. Give support the provider's code.",
  },
  "test-send-missing": {
    title: "The test text could not be found.",
    remedy: "Send another test text.",
  },

  // Bring-your-own keys (the provider's check before they are stored)
  "twilio-http-404": {
    title: "Twilio did not find the dealer's account with that Account SID. Nothing was stored.",
    remedy: "Check the Account SID with the dealer. If it was mistyped, use a different Account SID on the Twilio account step.",
  },
  "connections-unread": {
    title: "The dealer's connections could not be read, so nothing was created.",
    remedy: "Try again. If it keeps happening, reload the page.",
  },
  "onboarding-unread": {
    title: "The setup status could not be read just before sending, so nothing was sent.",
    remedy: "Try again. If it keeps happening, reload the page.",
  },
  "sendgrid-http-404": {
    title: "SendGrid did not find what it was asked for with this key. Nothing was stored.",
    remedy: "Check the key with the dealer and enter it again. Report it to engineering if it keeps happening.",
  },

  // Email (Task 15): platform settings
  "sendgrid-parent-not-configured": {
    title: "DealerDynamo's own SendGrid account is not set up on this system, so no SendGrid step can run.",
    remedy: "Report it to engineering.",
  },
  "sendgrid-ips-not-configured": { title: "DealerDynamo's sending addresses for SendGrid are not set up on this system.", remedy: "Report it to engineering." },
  "email-domain-not-configured": { title: "DealerDynamo's shared email domain is not set up on this system.", remedy: "Report it to engineering." },
  "dns-not-configured": { title: "DealerDynamo's DNS service is not set up on this system.", remedy: "Report it to engineering." },
  "dns-zone-mismatch": { title: "DealerDynamo's shared email domain and its DNS service do not match.", remedy: "Report it to engineering." },
  "sendgrid-parent-auth-failed": {
    title: "SendGrid did not accept the key it was called with.",
    remedy: "For a dealer's own account, enter a working key on the Keys step. Otherwise report it to engineering.",
  },
  "sendgrid-not-found": {
    title: "SendGrid did not find something it was asked for.",
    remedy: "Run the step again. Report it to engineering if it keeps happening.",
  },
  "connection-config-invalid": {
    title: "The dealer's email connection has settings DealerDynamo cannot read.",
    remedy: "Report it to engineering.",
  },
  // Sending domain and webhook
  "dns-record-out-of-scope": {
    title: "SendGrid asked for a DNS record outside this dealer's own part of DealerDynamo's domain, so nothing was written.",
    remedy: "Report it to engineering.",
  },
  "sendgrid-bad-public-key": {
    title: "SendGrid gave a signing key DealerDynamo cannot use for the webhook.",
    remedy: "Run the step again. Report it to engineering if it keeps happening.",
  },
  // Own domains
  "subdomain-required": {
    title: "The dealer's email account is not set up yet, so no domain can be added.",
    remedy: "Finish the earlier email steps first.",
  },
  "own-domain-is-platform-domain": {
    title: "That is DealerDynamo's own domain, not the dealer's.",
    remedy: "Enter the dealer's own domain, for example the one their website uses.",
  },
  "own-domain-already-verified": {
    title: "A different domain is already verified here, so it cannot be replaced.",
    remedy: "Changing a verified domain needs engineering.",
  },
  "sendgrid-unexpected-dns-record": {
    title: "SendGrid asked for DNS records DealerDynamo did not expect for this domain.",
    remedy: "Report it to engineering before trying again.",
  },
  "domain-not-verified": {
    title: "SendGrid did not find all the DNS records yet.",
    remedy: "Check with the dealer that every record below is published exactly as shown. New records can take up to a few hours to be seen. Then check again.",
  },
  "dmarc-missing": {
    title: "The DNS records were found, but the domain has no usable DMARC record.",
    remedy: "Ask the dealer to publish the DMARC record shown below (exactly one, on this exact domain), then check again.",
  },
  "dmarc-lookup-unavailable": {
    title: "The DMARC record could not be looked up just now.",
    remedy: "Check again in a few minutes.",
  },
  "own-domain-changed": {
    title: "The domain request changed since this page showed it, so nothing was checked.",
    remedy: "Someone requested another domain, or the same one again. The step now shows the domain requested now: verify that one if it is right.",
  },
  // Test email
  "email-undeliverable": {
    title: "Email to this address has bounced before, so it is not sent.",
    remedy: "Use another customer's address.",
  },
};

/**
 * The words of codes shared with texting whose texting words would be wrong for email (they name Twilio, a phone number or a text).
 * Used when the code is read on the email tab (`describeStepError(code, "Email")`).
 */
const emailReasons: Readonly<Record<string, ReasonDescription>> = {
  "provider-object-missing": {
    title: "Something DealerDynamo set up at SendGrid for this dealer no longer exists.",
    remedy: "Report it to engineering before running anything again.",
  },
  "webhooks-base-url-not-configured": {
    title: "The address SendGrid sends delivery results to is not set up on this system.",
    remedy: "Report it to engineering.",
  },
  "connection-create-refused": { title: "The SendGrid account's connection could not be recorded.", remedy: "Report it to engineering." },
  "connection-secret-refused": { title: "The SendGrid account's key could not be stored.", remedy: "Report it to engineering." },
  "connection-activate-refused": { title: "The SendGrid account's connection could not be switched on.", remedy: "Report it to engineering." },
  "connection-draft": {
    title: "A SendGrid connection was created for this account but never switched on.",
    remedy: "Report it to engineering before running this step again.",
  },
  "webhook-update-failed": {
    title: "SendGrid did not accept the new webhook address, so the old one is still in use.",
    remedy: "Run the Sending domain step again within 7 days, or deliveries, bounces and unsubscribes stop reaching the CRM.",
  },
  "webhook-promote-failed": {
    title: "The new webhook address could not be switched on in time.",
    remedy: "Run the step again.",
  },
  "webhook-promote-pending": {
    title: "The new webhook address is waiting to be switched on.",
    remedy: "Nothing to do: DealerDynamo finishes it within about 15 minutes.",
  },
  "test-send-no-customer": {
    title: "The address does not belong to a customer of this dealer.",
    remedy: "Use the email address of a customer already in this dealer's CRM, for example a staff member added as a customer.",
  },
  "no-sender-address": {
    title: "The store has no reply address for email yet.",
    remedy: "Ask engineering to set up the store's email intake address, then send again.",
  },
  "test-send-pending": {
    title: "A new test email is on its way.",
    remedy: "Nothing to do. The result shows here once it is reported.",
  },
  "test-send-failed": {
    title: "The test email was not delivered.",
    remedy: "Check the address, then send another. Give support the provider's code.",
  },
  "test-send-missing": {
    title: "The test email could not be found.",
    remedy: "Send another test email.",
  },
};

/** Codes with a provider's number after a colon: `brand-failed:30794`. */
const withProviderCode = /^(brand-failed|campaign-failed|test-send-failed):(\d{1,8})$/;
/** Twilio's own refusal: `twilio-21212`, or `twilio-http-400` without a Twilio code. */
const twilioCode = /^twilio-(?:http-)?(\d{1,8})$/;
/** SendGrid's refusal by its HTTP status: `sendgrid-http-400`. */
const sendGridCode = /^sendgrid-http-(\d{1,8})$/;

/** Whether the staff guide's table (`describeReason`) has wording for `code`: its fallback for an unknown code names the code. */
export function isGuideCode(code: string): boolean {
  return code !== "" && describeReason(code).title !== `The request was refused with code ${code}.`;
}

/** The onboarding codes with their own wording here (for the coupling test). */
export const onboardingReasonCodes: readonly string[] = Object.keys(reasons);

/** The codes with their own email wording (each also has texting words, or is the guide's). */
export const emailReasonCodes: readonly string[] = Object.keys(emailReasons);

/**
 * `code` (a step's `lastError`, a refusal's `reasonCode`, or a field error the server wrote as a code) in plain words. Onboarding
 * codes first, then the staff guide's codes (`describeReason`), whose fallback names an unknown code. A code carrying a provider's
 * number keeps it apart, for support.
 */
export function describeStepError(code: string, channel: Channel = "Sms"): StepErrorDescription {
  const words = (key: string) => (channel === "Email" && Object.hasOwn(emailReasons, key) ? emailReasons[key] : reasons[key]);
  const parameterised = withProviderCode.exec(code);
  if (parameterised !== null) {
    const base = parameterised[1] ?? "";
    const known = words(base);
    if (known !== undefined) return { ...known, code, providerCode: parameterised[2] ?? "" };
  }
  if (Object.hasOwn(reasons, code) || (channel === "Email" && Object.hasOwn(emailReasons, code))) {
    const known = words(code);
    if (known !== undefined) return { ...known, code };
  }
  // The guide's own Twilio codes (twilio-auth-failed, twilio-forbidden, ...) win over the generic Twilio refusal.
  const guide = describeReason(code);
  if (isGuideCode(code)) return { ...guide, code };
  const twilio = twilioCode.exec(code);
  if (twilio !== null) {
    return {
      title: "Twilio refused the request.",
      remedy: "Check what was entered and run the step again. Give support the provider's code if it keeps happening.",
      code,
      providerCode: twilio[1] ?? "",
    };
  }
  const sendGrid = sendGridCode.exec(code);
  if (sendGrid !== null) {
    return {
      title: "SendGrid refused the request.",
      remedy: "Check what was entered and run the step again. Give support the provider's code if it keeps happening.",
      code,
      providerCode: sendGrid[1] ?? "",
    };
  }
  return { ...guide, code };
}
