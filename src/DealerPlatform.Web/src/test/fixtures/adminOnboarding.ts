import type { components } from "../../api/schema";
import { fakeServerNow } from "./tenants";

export type AdminOnboarding = components["schemas"]["AdminOnboardingView"];
export type AdminStep = components["schemas"]["AdminStepView"];
type AdminUnit = components["schemas"]["AdminUnitView"];
type AdminRooftop = components["schemas"]["AdminRooftopView"];

/** The server's onboarding tracks and their steps, in order (`OnboardingSteps.Steps`; checked against the source by a fixture test). */
export const fakeOnboardingTrackSteps = {
  SmsBrand: ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"],
  SmsRooftop: ["number", "test-send", "live"],
  EmailGroup: ["subuser", "subdomain", "test-send", "live"],
  EmailRooftopDomain: ["domain-requested", "domain-verified", "live"],
  EmailGroupDomain: ["domain-requested", "domain-verified", "live"],
} as const satisfies Record<string, readonly string[]>;

export type FakeOnboardingTrack = keyof typeof fakeOnboardingTrackSteps;

/**
 * What a dealer is told about a stored error (`DealerReasonCodes.Messages`; checked against the source by a fixture test): only these
 * codes pass through, anything else is `provider-error` with the generic message.
 */
export const fakeDealerReasonMessages: Readonly<Record<string, string>> = {
  "twilio-auth-failed": "Twilio did not accept these credentials. Enter the current auth token of your Twilio account.",
  "twilio-account-not-active": "Your Twilio account is not active. Reactivate it with Twilio, then enter the keys again.",
  "twilio-account-mismatch": "These keys belong to a different Twilio account than the one on file.",
  "twilio-key-scope-missing": "The Twilio API key cannot read the account's phone numbers. Use a Standard API key.",
  "sendgrid-auth-failed": "SendGrid did not accept this API key.",
  "sendgrid-scope-missing": "The SendGrid API key is missing a required permission. Create a key with the documented permissions.",
  "provider-unreachable": "The provider could not be reached to check the keys. Try again in a few minutes.",
  "account-changed": "These keys belong to another provider account than the connected one. Contact DealerDynamo support to change accounts.",
  "provider-outcome-unknown": "We are confirming the result of this step with the provider.",
  "provider-unavailable": "The provider is temporarily unavailable. This step will be retried.",
  "test-send-pending": "The test message has been sent; we are waiting for its delivery result.",
  "webhook-promote-pending": "Your account's message notifications are being switched over. No action is needed.",
  "number-already-assigned": "That phone number is already in use. Contact DealerDynamo support.",
  "dealer-keys-not-verified": "Your provider keys have not been verified yet. Enter them on the Messaging providers page first.",
  "dealer-connection-missing": "Your provider account is not connected yet.",
  "service-not-found": "The messaging service was not found in your Twilio account.",
  "campaign-not-approved": "The messaging service's campaign is not approved yet.",
  "no-numbers": "The messaging service has no phone numbers.",
  "number-not-in-service": "That phone number is not in the messaging service.",
  "number-assigned-to-another-rooftop": "That phone number is already used by another of your stores.",
  "webhooks-changed": "The messaging service's webhook settings were changed outside DealerDynamo.",
  "adopted-service-missing": "The messaging service can no longer be found in your Twilio account.",
  "twilio-forbidden": "Twilio refused a request made with your API key. Check the key's permissions.",
  "sendgrid-forbidden": "SendGrid refused a request made with your API key. Check the key's permissions.",
  "sendgrid-not-connected": "Your SendGrid account is not connected yet.",
  "webhook-limit-reached": "Your SendGrid account has reached its limit of event webhooks.",
  "domain-not-verified": "Your domain's DNS records are not verified yet. Publish them, then check again.",
  "dmarc-missing": "Your domain has no DMARC record. Publish one, then check again.",
  "dmarc-lookup-unavailable": "Your domain's DMARC record could not be checked. This will be retried.",
  "own-domain-required": "Your own email account sends only from your own domain: verify a domain first.",
};

export const fakeGenericReasonCode = "provider-error";
export const fakeGenericReasonMessage = "Something went wrong at this step. DealerDynamo support can see the details and will follow up.";

/** `DealerReasonCodes.Describe`: the code and fixed message for a stored error, null/null when there is none. */
export function describeStoredError(stored: string | null | undefined): { reasonCode: string | null; message: string | null } {
  if (stored === null || stored === undefined || stored.trim() === "") return { reasonCode: null, message: null };
  const code = stored.trim();
  const message = fakeDealerReasonMessages[code];
  return message === undefined ? { reasonCode: fakeGenericReasonCode, message: fakeGenericReasonMessage } : { reasonCode: code, message };
}

/** One stored onboarding row (`integration.MessagingOnboarding`), as tests set it up. */
export interface OnboardingRowFixture {
  track: FakeOnboardingTrack;
  /** null: the whole group. */
  rooftopId: string | null;
  step: string;
  status: AdminStep["status"];
  /** Default: an hour before `fakeServerNow`. */
  updatedAt?: string;
  /** The stored error (a code or text); the fake describes it as the server does. */
  lastError?: string | null;
  /** Adopted from the dealer's own account (`{"adopted":true}` in the row's config). */
  adopted?: boolean;
  /** A business profile is stored for this row (SmsBrand `business-profile` only). */
  profile?: boolean;
}

const anHourAgo = new Date(fakeServerNow.getTime() - 60 * 60_000).toISOString();
const sameId = (a: string | null, b: string | null) => (a ?? "").toLowerCase() === (b ?? "").toLowerCase();

/**
 * `GET /api/admin/onboarding` as the server builds it (`OnboardingService.GetOverviewAsync` and `ProjectStep`), from the dealer's stores
 * (in name order, as the server orders them) and its stored rows:
 * - SmsBrand: the group, then each store with any SmsBrand row; SmsRooftop: every store; EmailGroup: the group; EmailRooftopDomain:
 *   each store with any row; EmailGroupDomain: the group.
 * - Every step of each unit, in the track's order; a step without a row is NotStarted with no time, no error and not adopted. A row of a
 *   step the track does not have is never shown.
 * - `hasProfile` on the SmsBrand `business-profile` step only (false without a row or profile), null elsewhere.
 */
export function adminOnboarding(rooftops: readonly AdminRooftop[], rows: readonly OnboardingRowFixture[] = []): AdminOnboarding {
  const stores = rooftops.map((r) => r.rooftopId);
  const withRows = (track: FakeOnboardingTrack) => stores.filter((id) => rows.some((r) => r.track === track && sameId(r.rooftopId, id)));
  const unit = (track: FakeOnboardingTrack, rooftopId: string | null): AdminUnit => ({
    rooftopId,
    steps: fakeOnboardingTrackSteps[track].map((step): AdminStep => {
      const row = rows.find((r) => r.track === track && sameId(r.rooftopId, rooftopId) && r.step === step);
      const hasProfile = track === "SmsBrand" && step === "business-profile" ? row?.profile === true : null;
      if (row === undefined) return { step, status: "NotStarted", updatedAt: null, hasProfile, adopted: false, reasonCode: null, message: null };
      return { step, status: row.status, updatedAt: row.updatedAt ?? anHourAgo, hasProfile, adopted: row.adopted ?? false, ...describeStoredError(row.lastError) };
    }),
  });
  return {
    tracks: [
      { track: "SmsBrand", units: [unit("SmsBrand", null), ...withRows("SmsBrand").map((id) => unit("SmsBrand", id))] },
      { track: "SmsRooftop", units: stores.map((id) => unit("SmsRooftop", id)) },
      { track: "EmailGroup", units: [unit("EmailGroup", null)] },
      { track: "EmailRooftopDomain", units: withRows("EmailRooftopDomain").map((id) => unit("EmailRooftopDomain", id)) },
      { track: "EmailGroupDomain", units: [unit("EmailGroupDomain", null)] },
    ],
  };
}
