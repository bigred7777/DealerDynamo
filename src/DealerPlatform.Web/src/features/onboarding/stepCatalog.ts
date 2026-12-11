import type { OnboardingTrack } from "./types";

export type { OnboardingTrack };

/**
 * Where a wizard step's status comes from:
 * - `step`: the server's onboarding step of the same track and name (`serverStep`), as `GET .../onboarding` returns it.
 * - `profile`: whether the brand unit's business details are saved (`hasProfile` on its `business-profile` step). The details are
 *   never returned, so the step only knows whether they exist.
 * - `connection`: the unit's Twilio connection in `GET .../connections` (the subaccount is a connection, not an onboarding step).
 * - `dealerAccount`: bring-your-own, the unit's dealer-owned connection of the track's channel exists (Twilio for texting, naming
 *   the dealer's Account SID; SendGrid for email).
 * - `dealerKeys`: bring-your-own, that connection's keys are stored and verified, and the connection is switched on.
 */
export type StepSource = "step" | "profile" | "connection" | "dealerAccount" | "dealerKeys";

/**
 * How the dealer's channel is set up: `managed` (DealerDynamo's own provider account creates everything) or `dealerOwned` (the
 * dealer's own account is connected). The server's steps are the same in both; the mode decides which wizard-only steps apply and
 * which actions complete the server's steps.
 */
export type AccountMode = "managed" | "dealerOwned";

const bothModes: readonly AccountMode[] = ["managed", "dealerOwned"];
const managedOnly: readonly AccountMode[] = ["managed"];
const dealerOwnedOnly: readonly AccountMode[] = ["dealerOwned"];

/** One wizard step: what staff read about it, and how it is completed. */
export interface StepDefinition {
  track: OnboardingTrack;
  /** The step's id in the wizard and the address (`?step=`). Unique within a tab (`onboardingTabs`). */
  id: string;
  /** The modes the step applies in. A step that does not apply is left out of the wizard for that mode. */
  modes: readonly AccountMode[];
  /**
   * The server step that sets this one up before it is run (the campaign action creates the messaging service and leaves its step
   * InProgress): while that step is not Done, or became Done after this step's last change, this step reads Not started.
   */
  preparedBy?: string;
  source: StepSource;
  /** The server's step name behind it (for `profile`, the step whose `hasProfile` it reads); null for the connection sources. */
  serverStep: string | null;
  /**
   * Other server steps this step completes together with its own (bring-your-own: connecting the dealer's messaging service marks
   * the business registration, the brand and the campaign done too). A refusal naming one of them names this step.
   */
  standsFor?: readonly string[];
  /**
   * Bring-your-own: the server step whose Done without the adoption marker means managed-mode progress (connecting is then refused
   * `mode-switch-not-supported`). Default the step's own `serverStep`. Email: the SendGrid account step (`subuser`), as the server checks.
   */
  adoptedMarkerOn?: string;
  title: string;
  /** What the step does, in plain words. */
  description: string;
  /** Shown while the step waits on the provider: what is happening and how long it usually takes. */
  waitingNote?: string;
  /** Who or what completes the step. */
  completedBy: string;
  /**
   * Completed by staff by hand (`setOnboardingStep`): only `SmsBrand/carrier-optout`, `SmsRooftop/live` and `EmailGroup/live`
   * (the server's `OnboardingSteps.Manual`). Every other step is completed only by the server, so it has no control that marks it done.
   */
  manual: boolean;
}

/**
 * The steps of each track in wizard order. The server's steps are the same for managed and bring-your-own accounts; the mode changes
 * which actions complete them, so each mode has its own entries where its actions differ:
 * - managed: "Business details" (the stored profile) and "Twilio account" (the subaccount connection) are the wizard's own; every
 *   server step has its own entry.
 * - bring-your-own: "Twilio account" (the dealer-owned connection) and "Keys" are the wizard's own; "Choose messaging service" stands
 *   for the four server steps the adoption completes together (`standsFor`); "Choose number" adopts a number of that service. Email:
 *   "SendGrid account" and "Keys" are the wizard's own; "Connect account" stands for the two server steps the connect action marks
 *   done (`subuser`, `subdomain`).
 * Ids are unique within a tab across both modes. `config/onboardingSteps.test.ts` checks the server-backed entries against the
 * server's `OnboardingSteps`.
 */
const catalog: Readonly<Record<OnboardingTrack, readonly StepDefinition[]>> = {
  SmsBrand: [
    {
      track: "SmsBrand",
      id: "business-details",
      source: "profile",
      serverStep: "business-profile",
      modes: managedOnly,
      title: "Business details",
      description:
        "The business's legal name, tax ID, address and a contact person, exactly as registered with the tax authorities. Twilio and the carriers check them against official records.",
      completedBy: "Done when staff save the business details here.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "subaccount",
      source: "connection",
      serverStep: null,
      modes: managedOnly,
      title: "Twilio account",
      description:
        "A Twilio account for this dealer under DealerDynamo's own Twilio account, so one dealer's texting never affects another's.",
      completedBy: "Done when DealerDynamo has created the account, after you run this step.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "own-account",
      source: "dealerAccount",
      serverStep: null,
      modes: dealerOwnedOnly,
      title: "Twilio account",
      description:
        "The dealer's own Twilio account, by its Account SID, and whether Twilio already answers STOP messages for it. Nothing is created in the dealer's account.",
      completedBy: "Done when staff save the dealer's Account SID here.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "own-keys",
      source: "dealerKeys",
      serverStep: null,
      modes: dealerOwnedOnly,
      title: "Keys",
      description:
        "The keys DealerDynamo uses in the dealer's Twilio account. Twilio checks them before they are stored; then staff switch the connection on.",
      completedBy: "Done when Twilio has accepted the keys and staff have switched the connection on.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "business-profile",
      source: "step",
      modes: managedOnly,
      serverStep: "business-profile",
      title: "Register business",
      description: "Sends the business details to Twilio, which reviews them before the brand can be registered.",
      waitingNote: "Twilio is reviewing the business details. This usually takes from a few hours to a few days.",
      completedBy: "Done when Twilio approves the business details.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "brand",
      source: "step",
      modes: managedOnly,
      serverStep: "brand",
      title: "Register brand",
      description: "Registers the dealer's brand with the carriers' texting registry.",
      waitingNote:
        "The carriers' registry is reviewing the brand. This usually takes a few days. For a public company, the contact person also gets an email they must answer.",
      completedBy: "Done when the carriers approve the brand.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "campaign",
      source: "step",
      modes: managedOnly,
      serverStep: "campaign",
      title: "Campaign",
      description: "Registers what the dealer will text customers about, with sample messages and how customers agree to receive texts.",
      waitingNote: "The carriers are reviewing the campaign. This can take several days.",
      completedBy: "Done when the carriers approve the campaign.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "messaging-service",
      source: "step",
      modes: managedOnly,
      serverStep: "messaging-service",
      preparedBy: "campaign",
      title: "Messaging service",
      description: "Connects the dealer's texting to DealerDynamo, so replies, delivery reports and opt-outs come back to the CRM.",
      completedBy: "Done when DealerDynamo has set up the service, after you run this step.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "own-service",
      source: "step",
      modes: dealerOwnedOnly,
      serverStep: "messaging-service",
      standsFor: ["business-profile", "brand", "campaign"],
      title: "Choose messaging service",
      description:
        "Connects one of the dealer's own Twilio messaging services, with its approved campaign and its numbers. DealerDynamo changes only the service's two webhook addresses, so replies, delivery reports and opt-outs come back to the CRM.",
      completedBy: "Done when DealerDynamo has connected the service, after you choose it here.",
      manual: false,
    },
    {
      track: "SmsBrand",
      id: "carrier-optout",
      source: "step",
      modes: bothModes,
      serverStep: "carrier-optout",
      title: "Carrier opt-out",
      description:
        "Confirms that Twilio will not answer STOP messages itself, or that the connection is set so the CRM does not answer them a second time.",
      completedBy: "Marked as done by staff once it is checked.",
      manual: true,
    },
  ],
  SmsRooftop: [
    {
      track: "SmsRooftop",
      id: "number",
      source: "step",
      modes: managedOnly,
      serverStep: "number",
      title: "Phone number",
      description: "Buys a local phone number for the store to text from.",
      completedBy: "Done when DealerDynamo has bought the number, after you run this step.",
      manual: false,
    },
    {
      track: "SmsRooftop",
      id: "own-number",
      source: "step",
      modes: dealerOwnedOnly,
      serverStep: "number",
      title: "Choose number",
      description: "Chooses which of the numbers in the dealer's connected messaging service the store texts from. Nothing is bought.",
      completedBy: "Done when DealerDynamo has made the number the store's, after you choose it here.",
      manual: false,
    },
    {
      track: "SmsRooftop",
      id: "test-send",
      source: "step",
      modes: bothModes,
      serverStep: "test-send",
      title: "Test text",
      description: "Sends a test text from the store's number to a real phone, to show that texting works.",
      waitingNote: "The test text is on its way. This step is done when the phone company reports it delivered.",
      completedBy: "Done when the test text is reported delivered.",
      manual: false,
    },
    {
      track: "SmsRooftop",
      id: "live",
      source: "step",
      modes: bothModes,
      serverStep: "live",
      title: "Go live",
      description: "Staff sign-off. From then on the store sends texts.",
      completedBy: "Marked as done by staff.",
      manual: true,
    },
  ],
  EmailGroup: [
    {
      track: "EmailGroup",
      id: "subuser",
      source: "step",
      modes: managedOnly,
      serverStep: "subuser",
      title: "SendGrid account",
      description: "A SendGrid account for this dealer under DealerDynamo's own SendGrid account, so one dealer's email never affects another's.",
      completedBy: "Done when DealerDynamo has set up the account, after you run this step.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "own-email-account",
      source: "dealerAccount",
      serverStep: null,
      modes: dealerOwnedOnly,
      title: "SendGrid account",
      description:
        "The dealer's own SendGrid account, saved as the dealer's email connection. Nothing is created or changed in the dealer's account by this step.",
      completedBy: "Done when staff save the dealer's SendGrid account here.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "own-email-keys",
      source: "dealerKeys",
      serverStep: null,
      modes: dealerOwnedOnly,
      title: "Keys",
      description: "The API key DealerDynamo uses in the dealer's SendGrid account. SendGrid checks it before it is stored; then staff switch the connection on.",
      completedBy: "Done when SendGrid has accepted the key and staff have switched the connection on.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "subdomain",
      source: "step",
      modes: managedOnly,
      serverStep: "subdomain",
      title: "Sending domain",
      description:
        "Sets up the dealer's sending address on a DealerDynamo domain, and the address SendGrid reports deliveries, bounces and unsubscribes to, so the dealer's email is trusted and its results come back to the CRM.",
      waitingNote: "The domain's records are spreading across the internet. This usually takes from a few minutes to a few hours.",
      completedBy: "Done when SendGrid confirms the domain.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "own-connect",
      source: "step",
      modes: dealerOwnedOnly,
      serverStep: "subdomain",
      standsFor: ["subuser"],
      adoptedMarkerOn: "subuser",
      title: "Connect account",
      description:
        "Adds DealerDynamo's signed event webhook to the dealer's SendGrid account, so deliveries, bounces, unsubscribes and spam reports come back to the CRM. The dealer's other webhooks are not touched.",
      completedBy: "Done when DealerDynamo has connected the account, after you run this step.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "test-send",
      source: "step",
      modes: bothModes,
      serverStep: "test-send",
      title: "Test email",
      description: "Sends a test email from one of the dealer's stores to a real customer's address, to show that email works.",
      waitingNote: "The test email is on its way. This step is done when SendGrid reports it delivered.",
      completedBy: "Done when the test email is reported delivered.",
      manual: false,
    },
    {
      track: "EmailGroup",
      id: "live",
      source: "step",
      modes: bothModes,
      serverStep: "live",
      title: "Go live",
      description: "Staff sign-off. From then on the dealer's stores send email.",
      completedBy: "Marked as done by staff.",
      manual: true,
    },
  ],
  EmailRooftopDomain: [
    {
      track: "EmailRooftopDomain",
      id: "store-domain-requested",
      source: "step",
      modes: bothModes,
      serverStep: "domain-requested",
      title: "Request the store's domain",
      description: "Sets up the store's own domain in SendGrid. DealerDynamo then shows the DNS records the dealer must publish for it.",
      completedBy: "Done when SendGrid has set up the domain, after you run this step.",
      manual: false,
    },
    {
      track: "EmailRooftopDomain",
      id: "store-domain-verified",
      source: "step",
      modes: bothModes,
      serverStep: "domain-verified",
      title: "Verify the store's domain",
      description: "Checks that the dealer has published the DNS records and a DMARC record for the domain.",
      completedBy: "Done when SendGrid finds the records and the DMARC record is found.",
      manual: false,
    },
    {
      track: "EmailRooftopDomain",
      id: "store-domain-live",
      source: "step",
      modes: bothModes,
      serverStep: "live",
      title: "Store's domain in use",
      description: "The store's email is sent from its own domain.",
      completedBy: "Done by DealerDynamo at the moment the domain is verified.",
      manual: false,
    },
  ],
  EmailGroupDomain: [
    {
      track: "EmailGroupDomain",
      id: "group-domain-requested",
      source: "step",
      modes: bothModes,
      serverStep: "domain-requested",
      title: "Request the dealer's domain",
      description:
        "Sets up the dealer's own domain in SendGrid, for every store without a domain of its own. DealerDynamo then shows the DNS records the dealer must publish for it.",
      completedBy: "Done when SendGrid has set up the domain, after you run this step.",
      manual: false,
    },
    {
      track: "EmailGroupDomain",
      id: "group-domain-verified",
      source: "step",
      modes: bothModes,
      serverStep: "domain-verified",
      title: "Verify the dealer's domain",
      description: "Checks that the dealer has published the DNS records and a DMARC record for the domain.",
      completedBy: "Done when SendGrid finds the records and the DMARC record is found.",
      manual: false,
    },
    {
      track: "EmailGroupDomain",
      id: "group-domain-live",
      source: "step",
      modes: bothModes,
      serverStep: "live",
      title: "Dealer's domain in use",
      description: "The dealer's stores send email from this domain, apart from stores with a domain of their own.",
      completedBy: "Done by DealerDynamo at the moment the domain is verified.",
      manual: false,
    },
  ],
};

/** The tracks the catalog describes, in the server's order. */
export const onboardingTracks: readonly OnboardingTrack[] = ["SmsBrand", "SmsRooftop", "EmailGroup", "EmailRooftopDomain", "EmailGroupDomain"];

/** The tracks each wizard tab shows, in lookup order (the store's track first is never assumed). Step ids are unique within a tab. */
export const onboardingTabs: Readonly<Record<"texting" | "email", readonly OnboardingTrack[]>> = {
  texting: ["SmsBrand", "SmsRooftop"],
  email: ["EmailGroup", "EmailRooftopDomain", "EmailGroupDomain"],
};

/** Every step of `track`, in order, whatever the mode (for checks against the server). */
export function allTrackSteps(track: OnboardingTrack): readonly StepDefinition[] {
  return catalog[track];
}

/** The wizard steps of `track` that apply in `mode`, in order. */
export function trackSteps(track: OnboardingTrack, mode: AccountMode): readonly StepDefinition[] {
  return catalog[track].filter((d) => d.modes.includes(mode));
}

/**
 * The wizard step a server step name (or a wizard step id, such as `subaccount`) stands for in `mode`, looked up in `tracks` in order:
 * the server names brand steps when it refuses a store's action (a phone number needs the brand's messaging service). In bring-your-own
 * mode `business-profile`, `brand` and `campaign` name "Choose messaging service" (`standsFor`).
 */
export function findStep(tracks: readonly OnboardingTrack[], name: string, mode: AccountMode = "managed"): StepDefinition | undefined {
  for (const track of tracks) {
    const steps = catalog[track].filter((d) => d.modes.includes(mode));
    const found =
      steps.find((d) => d.source === "step" && d.serverStep === name) ??
      steps.find((d) => d.standsFor?.includes(name) === true) ??
      catalog[track].find((d) => d.id === name);
    if (found !== undefined) return found;
  }
  return undefined;
}

/** A server step that has its own entry in a mode, with the server steps it completes together with it (`standsFor`). */
export interface ModeServerStep {
  step: string;
  standsFor: readonly string[];
}

/**
 * The server's steps of `track` that have their own entry in `mode`, in order, each with the steps it stands for: every server step
 * when managed; in bring-your-own mode `business-profile`, `brand`, `campaign` (texting) and `subuser` (email) are left out, because
 * the step that stands for them completes them. The wizard's own steps (no server step) are not listed. The dealer area shows these.
 */
export function serverStepsInMode(track: OnboardingTrack, mode: AccountMode): readonly ModeServerStep[] {
  return trackSteps(track, mode).flatMap((d) => (d.source === "step" && d.serverStep !== null ? [{ step: d.serverStep, standsFor: d.standsFor ?? [] }] : []));
}
