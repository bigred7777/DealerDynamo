import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { fakeOperatorId } from "../fakeAccount";
import { problemResponse } from "../handlers";
import { connection, type Connection, type Entitlement } from "./limits";
import { fakeServerNow } from "./tenants";

type StepView = components["schemas"]["OpsStepView"];
type StepStatus = StepView["status"];
type Overview = components["schemas"]["OpsOverviewView"];
export type Track = "SmsBrand" | "SmsRooftop" | "EmailGroup" | "EmailRooftopDomain" | "EmailGroupDomain";

/** The server's steps per track (`OnboardingSteps`), kept apart from the console's catalog on purpose: this models the server. */
const serverSteps: Readonly<Record<Track, readonly string[]>> = {
  SmsBrand: ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"],
  SmsRooftop: ["number", "test-send", "live"],
  EmailGroup: ["subuser", "subdomain", "test-send", "live"],
  EmailRooftopDomain: ["domain-requested", "domain-verified", "live"],
  EmailGroupDomain: ["domain-requested", "domain-verified", "live"],
};
const manualSteps = new Set(["SmsBrand/carrier-optout", "SmsRooftop/live", "EmailGroup/live"]);
const tracks = Object.keys(serverSteps) as Track[];

/** One stored step row, as a test sets it up. */
export interface StepRowFixture {
  track: Track;
  rooftopId?: string | null;
  step: string;
  status: Exclude<StepStatus, "NotStarted"> | "NotStarted";
  lastError?: string | null;
  providerRef?: string | null;
  /** ISO instant; default the fake's clock. */
  updatedAt?: string;
  updatedBy?: string;
  throughputPerMinute?: number | null;
  adopted?: boolean;
}

interface Row {
  id: string;
  track: Track;
  rooftopId: string | null;
  step: string;
  status: StepStatus;
  lastError: string | null;
  providerRef: string | null;
  updatedAt: string;
  updatedBy: string;
  rowVersion: string;
  throughputPerMinute: number | null;
  adopted: boolean;
}

export interface OnboardingRequest {
  method: string;
  /** The path after `/ops/tenants/{id}/onboarding` ("" for the GET), or "connections" / "entitlements". */
  path: string;
  ifMatch: string | null;
  body: unknown;
}

export interface FakeOnboardingOptions {
  /** The dealer's stores in name order (the server lists store units by name). */
  rooftops: readonly { id: string; name: string }[];
  rows?: StepRowFixture[];
  /** Units (null: the group) with stored business details. */
  profiles?: (string | null)[];
  connections?: Connection[];
  entitlements?: Entitlement[];
  /** Phone numbers (E.164) of customers who agreed to texts, for the test text. */
  optedInNumbers?: string[];
  /** Phone numbers (E.164) of customers who did not agree to texts (the test text is refused `sms-no-optin`). */
  numbersWithoutConsent?: string[];
  /** The store is in its quiet hours: a test text is refused `quiet-hours`. */
  quietHours?: boolean;
  /** The store has no number to send from (the test text is refused `no-sender-address`). */
  noSenderAddress?: boolean;
  /** The server's clock. Default `fakeServerNow`. */
  now?: () => Date;
  /** The business name in the campaign's opt-in wording. */
  brandName?: string;
  /** Bring-your-own: the dealers' own Twilio accounts the fake knows, by Account SID, with the keys Twilio accepts for each. */
  twilioAccounts?: Record<string, TwilioAccountFixture>;
  /** Email: the addresses of this dealer's customers (the test email must go to one). */
  emailCustomers?: string[];
  /** Email: customers' addresses that opted out of email (`email-opted-out`). */
  emailOptedOut?: string[];
  /** Email: customers' addresses flagged undeliverable (`email-undeliverable`). */
  emailUndeliverable?: string[];
  /** Email: stores with no crm inbound email address, the Reply-To (`no-sender-address`). */
  storesWithoutEmailIntake?: string[];
  /** Email, managed: the shared domain stays WaitingOnProvider after the subdomain action (DNS propagating). */
  subdomainWaits?: boolean;
  /** Email, bring-your-own: the dealers' own SendGrid accounts the fake knows, by the API key SendGrid accepts for each. */
  sendGridAccounts?: Record<string, SendGridAccountFixture>;
}

/** A dealer's own SendGrid account at the fake: its id, region and event webhooks. Every value is obviously fake. */
export interface SendGridAccountFixture {
  /** SendGrid's `user_id` (digits), what key verification records. */
  userId: string;
  /** The plan's number of event webhooks. Default 1. */
  maxWebhooks?: number;
  webhooks?: SendGridWebhookFixture[];
  /** SendGrid refuses (403) adding a webhook with this key. */
  refuseWebhookCreate?: boolean;
}

/** One event webhook of a dealer's own SendGrid account, by host. `fakeWebhookHost` is DealerDynamo's own. */
export interface SendGridWebhookFixture {
  id: string;
  host: string | null;
  /** For DealerDynamo's own host: whose route key it carries (this connection's, the default, or another one's). */
  of?: "this" | "another";
}

/** DealerDynamo's shared email domain in the fake (`Email:SharedParentDomain`). */
export const fakeSharedEmailDomain = "mail.dealerdynamo.test";

/** A dealer's own Twilio account at the fake: the keys it accepts and its messaging services. Every value is obviously fake. */
export interface TwilioAccountFixture {
  authToken: string;
  apiKey?: { sid: string; secret: string };
  services?: TwilioServiceFixture[];
  /** More services than were read (`truncated` in the list). */
  truncated?: boolean;
}

/** One messaging service of a dealer's own account. */
export interface TwilioServiceFixture {
  sid: string;
  friendlyName: string | null;
  /** Twilio's `campaign_status` (`VERIFIED` = approved), null for no campaign. */
  campaignStatus: string | null;
  /** The campaign's SID; null for a campaign record without one (the server then refuses `campaign-not-approved`). */
  campaignSid?: string | null;
  numbers: { sid: string; e164: string | null }[];
  numbersTruncated?: boolean;
  /** Where its webhooks point, by host (null when empty). `fakeWebhookHost` is DealerDynamo's own. */
  inboundHost: string | null;
  statusHost: string | null;
  /** For an address on DealerDynamo's own host: whose route key it carries (this connection's, the default, or another one's). */
  inboundOf?: "this" | "another";
  statusOf?: "this" | "another";
  useInboundWebhookOnNumber?: boolean;
  /** Twilio's `inbound_method`; default POST. */
  inboundMethod?: string;
}

/** DealerDynamo's own webhook host in the fake (`Webhooks:PublicBaseUrl`). */
export const fakeWebhookHost = "hooks.dealerdynamo.example";

export interface FakeOnboarding {
  handlers: HttpHandler[];
  requests: OnboardingRequest[];
  /** How many times the onboarding was read. */
  reads: () => number;
  /** The overview as the server would answer now. */
  overview: () => Overview;
  /** Someone or something (the reconciler, another operator) changes a step behind the page's back: a new row version. */
  setStep: (row: StepRowFixture) => void;
  /** The connections as the server holds them. */
  connections: () => Connection[];
  /** Answer requests to `path` ("" for the onboarding read, "sms/brand", "step", "business-profile", ...) with this instead. */
  answerWith: (path: string, respond: (() => Response | Promise<Response>) | undefined) => void;
  /** Another operator saves business details for the unit (null: the group) behind the page's back: a new profile version. */
  saveProfile: (rooftopId: string | null) => void;
  /** How many numbers the store has (senders), as the server counts them. */
  numbersOf: (rooftopId: string) => number;
  /** From now on, actions stop with their step InProgress until the returned function is called (which releases them all). */
  holdActions: () => () => void;
  /** From now on, adoption list reads are recorded and then wait until the returned function is called. */
  holdAdoptionList: () => () => void;
  /** Bring-your-own: the dealer's account at the fake (its services can be changed by a test, as the dealer would in Twilio). */
  twilioAccount: (accountSid: string) => TwilioAccountFixture | undefined;
  /** Bring-your-own: from now on Twilio refuses the stored keys (401), as after the dealer changed the Auth Token. */
  twilioRejectsKeys: () => void;
  /** Bring-your-own: the next key check is refused with this code (`twilio-key-scope-missing`, `provider-unreachable`, `account-changed`). */
  refuseNextKeys: (code: string) => void;
  /** Which store sends from each number (E.164), as the server's senders say. */
  assignedNumbers: () => ReadonlyMap<string, string>;
  /** A sender for the number exists already (for example from an earlier connection of the same store). */
  assignNumber: (e164: string, rooftopId: string, connectionId: string) => void;
  /** Someone changed the connection behind the page's back: it is now at this version (raw base64). */
  setConnectionVersion: (id: string, rowVersion: string) => void;
  /** Email: the dealer publishes the DNS records of `domain` (all, or the hosts given), as SendGrid would then find them. */
  publishRecords: (domain: string, hosts?: readonly string[]) => void;
  /** Email: the dealer publishes a DMARC record for `domain`. */
  publishDmarc: (domain: string) => void;
  /** Email: DNS does not answer DMARC look-ups (until called with false). */
  dmarcUnavailable: (unavailable?: boolean) => void;
  /** Email: the DNS records SendGrid asks for, for `domain` (made up, the same on every call). */
  recordsOf: (domain: string) => { host: string; type: string; data: string }[];
  /** Email, bring-your-own: the dealer's SendGrid account at the fake, by API key. */
  sendGridAccount: (apiKey: string) => SendGridAccountFixture | undefined;
  /** Email, bring-your-own: from now on SendGrid refuses the stored key (401), as after the dealer deleted it. */
  sendGridRejectsKey: () => void;
}

let sequence = 0;
const nextVersion = () => {
  sequence += 1;
  return btoa(`o${String(sequence).padStart(7, "0")}`);
};
const quoted = (rowVersion: string) => `"${rowVersion}"`;
const keyOf = (track: Track, rooftopId: string | null, step: string) => `${track}|${rooftopId ?? ""}|${step}`;
const invalid = (field: string, message: string) =>
  problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors: { [field]: message } });
const stale = () => problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
const required = () => problemResponse(428, "precondition-required", "This update needs an If-Match header.");
const refused = (reasonCode: string, extra: Record<string, unknown> = {}) =>
  problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode, ...extra });
/** 409 out of order: the actions name a reason code; the step and throughput endpoints send none (`null`). */
const outOfOrder = (blockingStep: string, reasonCode: string | null = "out-of-order") =>
  problemResponse(409, "onboarding-out-of-order", "An earlier onboarding step is not done.", {
    detail: `Finish "${blockingStep}" first.`,
    blockingStep,
    ...(reasonCode === null ? {} : { reasonCode }),
  });

// eslint-disable-next-line no-control-regex
const controlCharacters = /[\u0000-\u001f\u007f-\u009f]/;
const statuses: readonly StepStatus[] = ["InProgress", "WaitingOnProvider", "ActionRequired", "Done", "Failed"];
const states = /^[A-Z]{2}$/;

/**
 * A fake of one dealer's onboarding with the server's rules (OpsOnboardingEndpoints, OnboardingService, TwilioProvisioning):
 * - `GET .../onboarding`: the group's SmsBrand unit, then each store with SmsBrand rows (by name); one SmsRooftop unit per store; the
 *   group's EmailGroup and EmailGroupDomain units; EmailRooftopDomain units for stores with rows. Unwritten steps NotStarted with no
 *   row. `business-profile` carries `hasProfile` and `profileRowVersion`; `campaign` its `throughputPerMinute`.
 * - `PUT .../business-profile`: the server's validation (400 `errors` by field, never echoing a value); 409 `business-profile-in-review`
 *   while the registration waits; If-Match on the profile (428 when one exists and none is sent, 412 when stale or sent for none);
 *   creates the unit's step NotStarted; 200 `{rooftopId, hasProfile, rowVersion}` with the ETag.
 * - `POST .../{track}/{step}`: reason required; only the manual steps take any status, others only InProgress or ActionRequired (409
 *   `onboarding-step-provisioned`); Done needs every earlier step Done (409 `onboarding-out-of-order` with `blockingStep`, no reason
 *   code); If-Match once the row exists (428 / 412), none when it does not (412); clears `lastError`; 200 with the step and its ETag.
 * - The `/sms/*` actions with their preconditions and refusals (409 `onboarding-out-of-order` with `blockingStep` and a reason code;
 *   409 `provisioning-failed` with a reason code), answering 200 with the step as stored. A waiting or done step's action answers the
 *   stored state. After `holdActions()`, an action stops with its step InProgress (as the real server records its intent) until
 *   released.
 * - The campaign text, the throughput (If-Match on the campaign step, required), the store unit revert, the connections and the
 *   contract limits.
 * - One action per dealer and channel at a time (409 `provisioning-busy` while another of the same channel runs, as the server's
 *   per-channel lock: a texting action does not wait for an email one); managed actions refused
 *   (409 `account-mode-dealer-owned`) when texting is the dealer's own account (a dealer's connection, or the contract limit with no
 *   connection). An `answerWith` override's provider failure is recorded on the step as the server would (502
 *   `provider-outcome-unknown` / 503 `provider-unavailable`: InProgress with the code; 422 or `twilio-auth-failed`: ActionRequired).
 * - The GET carries a `Date` header from the fake's clock.
 * Simplified on purpose: the order of some validations differs from the server's (a refusal may name another invalid field first);
 * a store is "live" here when its `live` step is Done (the server also needs its brand track Done).
 * - Bring-your-own Twilio (Task 14): `POST .../connections` (validation, `account-mode-mismatch`, a Draft connection, the route key in
 *   the 201 only), `PUT .../connections/{id}/secret` (If-Match; a dealer's keys checked against `twilioAccounts`; a refusal stores
 *   nothing, records the code and carries the new ETag: 400 with the code in `errors.credentials`, 409 `account-changed`; success sets
 *   the hint, `verifiedAccountRef` and AuthFailed → Active), `.../status` and `.../stop-reply` with the server's order of checks, the
 *   adoption list (`assignedRooftopId` from the senders), `adopt-service` (the server's refusals in order; consent for replaced hosts;
 *   the four brand steps Done, adopted) and `adopt-number`. `twilioRejectsKeys()` makes Twilio answer 401 (502 `twilio-auth-failed`,
 *   an Active connection AuthFailed). Webhook ownership is per address (`inboundOf`, `statusOf`); a store's contract limit wins over
 *   the group's; a sender is the store's own only on the same connection. The test text is queued whatever the connection's status,
 *   as the server's queue does (the send gate blocks it later).
 * - Email (Task 15): `email/subuser` (a keyed group connection answered as it is; else an Active platform connection and the step
 *   Done), `email/subdomain` (subuser first; Done, or WaitingOnProvider with `subdomainWaits`; a Done step re-runs and stays Done),
 *   `email/test-send` (the server's order: fields, store, lock, `sendgrid-not-connected`, steps, customer, `own-domain-required`, the
 *   store's Reply-To, consent, undeliverable; the group's step stays Done only while the chosen store is live), `email/own-domain`
 *   (domain rules, platform domain, `subdomain-required`, `own-domain-already-verified`, the verified domain's records read back,
 *   another domain re-points an unverified unit; records carry `valid`), `GET email/own-domain` (read only, writes nothing),
 *   `email/own-domain/verify` (records published, then DMARC: `domain-not-verified`, `dmarc-lookup-unavailable`, `dmarc-missing`;
 *   success marks verified and the unit's live Done; a verified domain is never demoted), `email/adopt` (the server's order of
 *   refusals; `webhook-limit-reached` and `webhooks-would-be-replaced` with `webhookHosts`; the connect steps Done, adopted), the
 *   `EmailGroup/live` sign-off's `own-domain-required`, SendGrid key checks against `sendGridAccounts` (`sendgrid-auth-failed`,
 *   `account-changed`). The email live rule is `ChannelLiveStatus`'s, in both modes.
 * Not modelled: the messaging service's `webhook-update-failed` re-run, the store revert's AuthFailed connection case, the URL
 * update's own failures, webhook promotion, SendGrid's per-record state between checks (a record reads found as soon as it is
 * published) and the email actions' provider failures (use `answerWith`).
 * The reconciler never runs by itself: tests move waiting steps with `setStep`.
 */
export function fakeOnboarding(tenantId: string, options: FakeOnboardingOptions): FakeOnboarding {
  const now = options.now ?? (() => fakeServerNow);
  const rows = new Map<string, Row>();
  const profiles = new Map<string, string>();
  let connections = [...(options.connections ?? [])];
  const requests: OnboardingRequest[] = [];
  const overrides = new Map<string, () => Response | Promise<Response>>();
  let readCount = 0;
  let numberCount = 0;
  const senders = new Map<string, number>();
  const same = (id: unknown) => String(id).toLowerCase() === tenantId.toLowerCase();
  const storeIds = () => options.rooftops.map((r) => r.id);

  let writes = 0;
  const stamp = () => {
    writes += 1;
    return new Date(now().getTime() + writes).toISOString();
  };
  const put = (fixture: StepRowFixture) => {
    const rooftopId = fixture.rooftopId ?? null;
    const key = keyOf(fixture.track, rooftopId, fixture.step);
    const existing = rows.get(key);
    rows.set(key, {
      id: existing?.id ?? `00000000-0000-4000-8000-0000000d${String(rows.size + 1).padStart(4, "0")}`,
      track: fixture.track,
      rooftopId,
      step: fixture.step,
      status: fixture.status,
      lastError: fixture.lastError ?? null,
      providerRef: fixture.providerRef ?? existing?.providerRef ?? null,
      // Every write a moment later than the one before (as the server's clock moves), so writes can be ordered by time.
      updatedAt: fixture.updatedAt ?? stamp(),
      updatedBy: fixture.updatedBy ?? fakeOperatorId,
      rowVersion: nextVersion(),
      throughputPerMinute: fixture.throughputPerMinute ?? existing?.throughputPerMinute ?? null,
      adopted: fixture.adopted ?? existing?.adopted ?? false,
    });
  };
  for (const row of options.rows ?? []) put(row);
  for (const unit of options.profiles ?? []) {
    if (rows.get(keyOf("SmsBrand", unit, "business-profile")) === undefined) put({ track: "SmsBrand", rooftopId: unit, step: "business-profile", status: "NotStarted" });
    profiles.set(unit ?? "", nextVersion());
  }
  const row = (track: Track, rooftopId: string | null, step: string) => rows.get(keyOf(track, rooftopId, step));
  const status = (track: Track, rooftopId: string | null, step: string): StepStatus => row(track, rooftopId, step)?.status ?? "NotStarted";

  const stepView = (track: Track, rooftopId: string | null, step: string): StepView => {
    const r = row(track, rooftopId, step);
    const isProfile = track === "SmsBrand" && step === "business-profile";
    const profile = isProfile && r !== undefined ? profiles.get(rooftopId ?? "") : undefined;
    return {
      step,
      status: r?.status ?? "NotStarted",
      id: r?.id ?? null,
      providerRef: r?.providerRef ?? null,
      lastError: r?.lastError ?? null,
      updatedAt: r?.updatedAt ?? null,
      updatedBy: r?.updatedBy ?? null,
      rowVersion: r?.rowVersion ?? null,
      hasProfile: isProfile ? profile !== undefined : null,
      profileRowVersion: profile ?? null,
      throughputPerMinute: track === "SmsBrand" && step === "campaign" ? (r?.throughputPerMinute ?? null) : null,
      adopted: r?.adopted ?? false,
    };
  };
  const unit = (track: Track, rooftopId: string | null) => ({ rooftopId, steps: serverSteps[track].map((s) => stepView(track, rooftopId, s)) });
  const withRows = (track: Track) => storeIds().filter((id) => [...rows.values()].some((r) => r.track === track && r.rooftopId === id));
  const overview = (): Overview => ({
    tracks: [
      { track: "SmsBrand", units: [unit("SmsBrand", null), ...withRows("SmsBrand").map((id) => unit("SmsBrand", id))] },
      { track: "SmsRooftop", units: storeIds().map((id) => unit("SmsRooftop", id)) },
      { track: "EmailGroup", units: [unit("EmailGroup", null)] },
      { track: "EmailRooftopDomain", units: withRows("EmailRooftopDomain").map((id) => unit("EmailRooftopDomain", id)) },
      { track: "EmailGroupDomain", units: [unit("EmailGroupDomain", null)] },
    ],
  });

  const entitled = (key: string, rooftopId: string | null) =>
    (options.entitlements ?? []).find((e) => e.key === key && e.rooftopId === rooftopId)?.value ??
    (options.entitlements ?? []).find((e) => e.key === key && e.rooftopId === null)?.value;
  const dealerOwned = () => {
    const live = connections.filter((c) => c.channel === "Sms" && c.status !== "Disabled");
    return live.length > 0 ? live.some((c) => c.ownership === "Dealer") : entitled("sms.dealerOwnedAccount", null) === "true";
  };
  const emailDealerOwned = () => {
    const live = connections.filter((c) => c.channel === "Email" && c.status !== "Disabled");
    return live.length > 0 ? live.some((c) => c.ownership === "Dealer") : entitled("email.dealerOwnedAccount", null) === "true";
  };
  const ownBrandOf = (storeId: string) => (status("SmsBrand", storeId, "business-profile") === "Done" ? storeId : null);
  const unitConnection = (rooftopId: string | null) =>
    connections.find((c) => c.provider === "Twilio" && c.channel === "Sms" && c.rooftopId === rooftopId && c.status !== "Disabled");
  const view = (action: string, rooftopId: string | null, track: Track, step: string, extra: Record<string, unknown> = {}) => {
    const r = row(track, rooftopId, step);
    return HttpResponse.json({ action, rooftopId, step, status: r?.status ?? null, providerRef: r?.providerRef ?? null, lastError: r?.lastError ?? null, ...extra });
  };
  /** Set by `holdAdoptionList()`: the adoption list waits on it after recording the request. */
  let listGate: Promise<void> | undefined;
  /** Set by `holdActions()`: actions wait on it after recording their intent. */
  let gate: Promise<void> | undefined;
  /** Runs an action: InProgress at once (its intent), held while `gate` is set, then the final state. */
  const act = async (track: Track, rooftopId: string | null, step: string, final: Omit<StepRowFixture, "track" | "rooftopId" | "step">) => {
    if (gate !== undefined) {
      put({ track, rooftopId, step, status: "InProgress", updatedBy: fakeOperatorId });
      await gate;
    }
    put({ track, rooftopId, step, updatedBy: "twilio-provisioning", ...final });
  };

  const record = async (request: Request, path: string): Promise<unknown> => {
    let body: unknown = undefined;
    if (request.method !== "GET" && request.headers.get("Content-Type")?.includes("json") === true) body = await request.clone().json();
    requests.push({ method: request.method, path, ifMatch: request.headers.get("If-Match"), body });
    return body;
  };
  const base = "/ops/tenants/:tenantId/onboarding";
  type Body = Record<string, unknown>;
  const text = (value: unknown) => (typeof value === "string" ? value.trim() : "");
  const rooftopOf = (body: Body) => (typeof body["rooftopId"] === "string" ? body["rooftopId"] : null);
  const knownStore = (rooftopId: string | null) => rooftopId === null || storeIds().includes(rooftopId);
  const notFound = () => problemResponse(404, "not-found", "No such rooftop for this tenant.");

  /** The step each action records a provider failure on (the real server's FailAsync). */
  const failureStep: Partial<Record<string, { track: Track | "EmailDomain"; step: string }>> = {
    "email/subuser": { track: "EmailGroup", step: "subuser" },
    "email/subdomain": { track: "EmailGroup", step: "subdomain" },
    "email/own-domain": { track: "EmailDomain", step: "domain-requested" },
    "email/own-domain/verify": { track: "EmailDomain", step: "domain-verified" },
    "sms/business-profile": { track: "SmsBrand", step: "business-profile" },
    "sms/brand": { track: "SmsBrand", step: "brand" },
    "sms/campaign": { track: "SmsBrand", step: "campaign" },
    "sms/messaging-service": { track: "SmsBrand", step: "messaging-service" },
    "sms/number": { track: "SmsRooftop", step: "number" },
  };
  /** An overriding answer that the real server would also have recorded on the step: do the same. */
  const recordOverride = async (path: string, body: Body, response: Response) => {
    const target = failureStep[path];
    if (target === undefined || response.status < 422) return;
    const problem = (await response.clone().json().catch(() => ({}))) as { reasonCode?: unknown };
    const code = typeof problem.reasonCode === "string" ? problem.reasonCode : undefined;
    if (code === undefined) return;
    const rooftopId = rooftopOf(body);
    const track: Track = target.track === "EmailDomain" ? (rooftopId === null ? "EmailGroupDomain" : "EmailRooftopDomain") : target.track;
    const by = path.startsWith("email/") ? "sendgrid-provisioning" : "twilio-provisioning";
    if (code === "provider-outcome-unknown" || code === "provider-unavailable") {
      put({ track, rooftopId, step: target.step, status: "InProgress", lastError: code, updatedBy: by });
    } else if (response.status === 422 || code === "twilio-auth-failed" || code === "sendgrid-parent-auth-failed") {
      put({ track, rooftopId, step: target.step, status: "ActionRequired", lastError: code, updatedBy: by });
    }
  };
  const managedActions = new Set(["sms/subaccount", "sms/business-profile", "sms/brand", "sms/campaign", "sms/messaging-service", "sms/number"]);
  /** The channels with an action running: the server's lock is per channel (`dd-sms-provisioning:` and `dd-email-provisioning:`). */
  const running = new Set<"sms" | "email">();
  /** The refusals the server makes before taking the dealer's lock (the store not being a brand unit). */
  const beforeLock = (path: string, body: Body): Response | undefined => {
    const rooftopId = rooftopOf(body);
    if (rooftopId === null || !knownStore(rooftopId)) return undefined;
    if (path === "sms/subaccount" && !profiles.has(rooftopId)) return refused("not-a-brand-unit");
    if (path === "sms/campaign" && ownBrandOf(rooftopId) === null) {
      return refused(entitled("sms.campaignPerRooftop", rooftopId) === "true" ? "campaign-per-rooftop-not-supported" : "not-a-brand-unit");
    }
    return undefined;
  };
  /** The adoption actions' refusals made before the dealer's lock (OpsAdoptionEndpoints, then TwilioAdoption up to `LockAsync`). */
  const beforeAdoptionLock = (path: string, body: Body): Response | undefined => {
    if (path === "sms/adopt-service") {
      const sid = body["messagingServiceSid"];
      if (typeof sid !== "string" || sid.trim() === "") return invalid("messagingServiceSid", "Required.");
      if (!isSid(sid.trim())) return invalid("messagingServiceSid", "Not valid.");
    } else if (path === "sms/adopt-number") {
      const rooftopId = body["rooftopId"];
      if (typeof rooftopId !== "string" || rooftopId === "") return invalid("rooftopId", "Required.");
      const sid = body["phoneNumberSid"];
      if (typeof sid !== "string" || sid.trim() === "") return invalid("phoneNumberSid", "Required.");
      if (!isSid(sid.trim())) return invalid("phoneNumberSid", "Not valid.");
    } else {
      return undefined;
    }
    if (!knownStore(rooftopOf(body))) return notFound();
    if (!dealerOwned()) return refused("not-dealer-owned");
    return undefined;
  };
  /**
   * The email actions' refusals made before the dealer's lock (`SendGridProvisioning`, `SendGridAdoption` up to `LockAsync`): the
   * request's own fields, the mode, the store.
   */
  const beforeEmailLock = (path: string, body: Body): Response | undefined => {
    switch (path) {
      case "email/subuser":
      case "email/subdomain":
        return emailDealerOwned() ? refused("account-mode-dealer-owned") : undefined;
      case "email/test-send": {
        const rooftopId = rooftopOf(body);
        if (rooftopId === null) return invalid("rooftopId", "Required.");
        if (emailPoint(body["to"]) === undefined) return invalid("to", "Not valid.");
        return knownStore(rooftopId) ? undefined : notFound();
      }
      case "email/own-domain": {
        const domain = normalizeDomain(body["domain"]);
        if (domain === undefined) return invalid("domain", "Not valid.");
        if (isPlatformDomain(domain)) return invalid("domain", "own-domain-is-platform-domain");
        return knownStore(rooftopOf(body)) ? undefined : notFound();
      }
      case "email/own-domain/verify":
        return knownStore(rooftopOf(body)) ? undefined : notFound();
      case "email/adopt":
        return emailDealerOwned() ? undefined : refused("not-dealer-owned");
      default:
        return undefined;
    }
  };
  /** The request an action is answering (for the business-profile action's If-Match). */
  let currentRequest: Request | undefined;
  const action = (path: string, handle: (body: Body) => Response | Promise<Response>) =>
    http.post(`${base}/${path}`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, path)) ?? {}) as Body;
      const override = overrides.get(path);
      if (override !== undefined) {
        const response = await override();
        await recordOverride(path, body, response);
        return response;
      }
      // As the server: the mode and the store's brand unit are checked before the dealer's lock is taken.
      if (managedActions.has(path) && dealerOwned()) return refused("account-mode-dealer-owned");
      const emailEarly = beforeEmailLock(path, body);
      if (emailEarly !== undefined) return emailEarly;
      const adoptionEarly = beforeAdoptionLock(path, body);
      if (adoptionEarly !== undefined) return adoptionEarly;
      const early = beforeLock(path, body);
      if (early !== undefined) return early;
      // One action per dealer and channel at a time (the server's application lock, one per channel).
      const channel = path.startsWith("email/") ? "email" : "sms";
      if (running.has(channel)) return refused("provisioning-busy");
      running.add(channel);
      currentRequest = request;
      try {
        return await handle(body);
      } finally {
        running.delete(channel);
        currentRequest = undefined;
      }
    });

  function validateProfile(body: Body): Response | undefined {
    const errors: Record<string, string> = {};
    const address = (body["address"] ?? null) as Body | null;
    const contact = (body["contact"] ?? null) as Body | null;
    const textField = (field: string, value: unknown, max: number) => {
      const t = text(value);
      if (t === "") errors[field] = "Required.";
      else if (t.length > max || controlCharacters.test(t)) errors[field] = `At most ${String(max)} characters, without control characters.`;
    };
    textField("legalName", body["legalName"], 200);
    if (!/^(?:\d{2}-\d{7}|\d{9})$/.test(text(body["ein"]))) errors["ein"] = "Must be NN-NNNNNNN or 9 digits.";
    if (address === null) errors["address"] = "Required.";
    textField("address.street", address?.["street"], 200);
    textField("address.city", address?.["city"], 200);
    if (!states.test(text(address?.["state"]).toUpperCase())) errors["address.state"] = "Must be a 2-letter US state code.";
    if (!/^\d{5}(?:-\d{4})?$/.test(text(address?.["postalCode"]))) errors["address.postalCode"] = "Must be a ZIP code (NNNNN or NNNNN-NNNN).";
    if (contact === null) errors["contact"] = "Required.";
    textField("contact.firstName", contact?.["firstName"], 100);
    textField("contact.lastName", contact?.["lastName"], 100);
    if (!/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(text(contact?.["email"]))) errors["contact.email"] = "Must be a valid email address.";
    if (text(contact?.["phone"]).replace(/[^\d]/g, "").length < 10) errors["contact.phone"] = "Must be a valid phone number.";
    const website = text(body["website"]);
    if (website !== "" && !/^https?:\/\/[^/\s]+\.[^/\s]+/.test(website)) errors["website"] = "Must be an http(s) URL of at most 200 characters.";
    return Object.keys(errors).length === 0
      ? undefined
      : problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors });
  }

  // ---- bring-your-own Twilio (connections, keys, adoption) ----------------------------------------------------------------------
  const accounts = options.twilioAccounts ?? {};
  /** Which store sends from each number (E.164), as the server's senders. */
  const assigned = new Map<string, string>();
  /** The connection each assigned number's sender belongs to. */
  const assignedConnection = new Map<string, string>();
  /** A store's value of a contract limit wins over the group's (`EntitlementService.ValueAsync`). */
  const limitFor = (key: string, rooftopId: string, fallback: string) =>
    (options.entitlements ?? []).find((e) => e.key === key && e.rooftopId === rooftopId)?.value ??
    (options.entitlements ?? []).find((e) => e.key === key && e.rooftopId === null)?.value ??
    fallback;
  let keysRejected = false;
  let nextKeyRefusal: string | undefined;
  let connectionCount = 0;
  const conflict = (reasonCode: string, title: string) => problemResponse(409, "conflict", title, { detail: reasonCode, reasonCode });
  const configOf = (c: Connection): Record<string, unknown> => (typeof c.config === "object" && c.config !== null ? (c.config as Record<string, unknown>) : {});
  const configText = (c: Connection | undefined, name: string) => {
    const value = c === undefined ? undefined : configOf(c)[name];
    return typeof value === "string" && value !== "" ? value : undefined;
  };
  const replaceConnection = (id: string, change: (c: Connection) => Connection) => {
    connections = connections.map((c) => (c.id === id ? { ...change(c), rowVersion: nextVersion() } : c));
    return connections.find((c) => c.id === id);
  };
  const etagHeader = (c: Connection | undefined) => ({ ETag: quoted(c?.rowVersion ?? "") });
  const isSid = (value: string) => value.length > 0 && value.length <= 64 && /^[A-Za-z0-9]+$/.test(value);
  /** The unit's dealer-owned connection the server's adoption uses (`TwilioProvisioning.UnitConnectionAsync`). */
  const dealerConnection = (rooftopId: string | null) => {
    const found = unitConnection(rooftopId);
    return found?.ownership === "Dealer" ? found : undefined;
  };
  const verified = (c: Connection) => c.secretVersion > 0 && configText(c, "accountSid") !== undefined && configText(c, "verifiedAccountRef") === configText(c, "accountSid");
  /** The checks every adoption call makes before calling Twilio: the unit's connection and its verified keys. */
  const adoptionUnit = (rooftopId: string | null): { connection: Connection; account: TwilioAccountFixture } | Response => {
    const c = dealerConnection(rooftopId);
    if (c === undefined) return refused("dealer-connection-missing");
    const account = accounts[configText(c, "accountSid") ?? ""];
    if (!verified(c) || account === undefined) return refused("dealer-keys-not-verified");
    return { connection: c, account };
  };
  /** Twilio answered 401 to the stored keys: the server marks an Active connection AuthFailed and answers 502. */
  const keysRefusedByTwilio = (c: Connection) => {
    replaceConnection(c.id, (x) => ({ ...x, status: x.status === "Active" ? "AuthFailed" : x.status, lastError: "twilio-auth-failed" }));
    return problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "twilio-auth-failed" });
  };
  const serviceView = (c: Connection, service: TwilioServiceFixture) => ({
    sid: service.sid,
    friendlyName: service.friendlyName,
    campaignSid: service.campaignStatus === null ? null : campaignSidOf(service),
    campaignStatus: service.campaignStatus,
    numbers: service.numbers.map((n) => ({ sid: n.sid, e164: n.e164, assignedRooftopId: n.e164 === null ? null : (assigned.get(n.e164) ?? null) })),
    numbersTruncated: service.numbersTruncated ?? false,
    inboundRequestHost: service.inboundHost,
    inboundIsOurs: service.inboundHost === fakeWebhookHost,
    statusCallbackHost: service.statusHost,
    statusIsOurs: service.statusHost === fakeWebhookHost,
    useInboundWebhookOnNumber: service.useInboundWebhookOnNumber ?? false,
    adopted: configText(c, "messagingServiceSid") === service.sid,
  });
  /** The hosts adopting would replace without consent, per address: another host, or ours carrying another connection's route key. */
  const replacedHosts = (service: TwilioServiceFixture) => {
    const replaced = (host: string | null, of: "this" | "another" | undefined) => host !== null && (host !== fakeWebhookHost || of === "another");
    const hosts = [
      ...(replaced(service.inboundHost, service.inboundOf) && service.inboundHost !== null ? [service.inboundHost] : []),
      ...(replaced(service.statusHost, service.statusOf) && service.statusHost !== null ? [service.statusHost] : []),
    ];
    return [...new Set(hosts)];
  };
  const campaignSidOf = (service: TwilioServiceFixture) => (service.campaignSid === undefined ? `${service.sid}Campaign` : service.campaignSid);
  const ownedByThis = (service: TwilioServiceFixture) =>
    service.inboundHost === fakeWebhookHost && service.statusHost === fakeWebhookHost && service.inboundOf !== "another" && service.statusOf !== "another";

  // ---- email (SendGridProvisioning, SendGridAdoption, ChannelLiveStatus) --------------------------------------------------------
  const sendGridAccounts = options.sendGridAccounts ?? {};
  const published = new Set<string>();
  const dmarc = new Set<string>();
  let dmarcDown = false;
  let sendGridKeyRejected = false;
  let webhookCount = 0;
  const emailPoint = (value: unknown) => {
    const t = text(value).toLowerCase();
    return /^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(t) ? t : undefined;
  };
  const normalizeDomain = (value: unknown) => {
    const domain = text(value).replace(/\.$/, "").toLowerCase();
    if (domain.length < 4 || domain.length > 200) return undefined;
    const labels = domain.split(".");
    if (labels.length < 2 || !labels.every((l) => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(l))) return undefined;
    return /^(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$/.test(labels[labels.length - 1] ?? "") ? domain : undefined;
  };
  const isPlatformDomain = (domain: string) =>
    domain === fakeSharedEmailDomain || domain.endsWith(`.${fakeSharedEmailDomain}`) || fakeSharedEmailDomain.endsWith(`.${domain}`);
  /** The CNAMEs SendGrid asks for (made up): a mail record and two DKIM records. */
  const recordsOf = (domain: string) => [
    { host: `em1234.${domain}`, type: "cname", data: "u1234.wl.sendgrid.test" },
    { host: `s1._domainkey.${domain}`, type: "cname", data: "s1.domainkey.u1234.wl.sendgrid.test" },
    { host: `s2._domainkey.${domain}`, type: "cname", data: "s2.domainkey.u1234.wl.sendgrid.test" },
  ];
  const recordViews = (domain: string) => recordsOf(domain).map((r) => ({ ...r, valid: published.has(r.host) }));
  const domainTrack = (rooftopId: string | null): Track => (rooftopId === null ? "EmailGroupDomain" : "EmailRooftopDomain");
  const trackDone = (track: Track, rooftopId: string | null) => serverSteps[track].every((step) => status(track, rooftopId, step) === "Done");
  const adoptedDone = (step: string) => {
    const r = row("EmailGroup", null, step);
    return r?.status === "Done" && r.adopted;
  };
  const emailConnected = () => adoptedDone("subuser") && adoptedDone("subdomain");
  const ownDomainOf = (rooftopId: string) => trackDone("EmailRooftopDomain", rooftopId) || trackDone("EmailGroupDomain", null);
  /** `ChannelLiveStatus.EmailLive`, in the dealer's email mode. */
  const emailLive = (rooftopId: string) =>
    emailDealerOwned()
      ? emailConnected() && ownDomainOf(rooftopId) && status("EmailGroup", null, "test-send") === "Done" && status("EmailGroup", null, "live") === "Done"
      : trackDone("EmailGroup", null) || (ownDomainOf(rooftopId) && status("EmailGroup", null, "subuser") === "Done" && status("EmailGroup", null, "subdomain") === "Done");
  const groupEmailConnection = () => {
    const live = connections.filter((c) => c.provider === "SendGrid" && c.channel === "Email" && c.rooftopId === null && c.status !== "Disabled");
    return live.find((c) => c.status === "Active") ?? [...live].sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0];
  };
  /** The dealer's own account the email actions use (`SendGridAdoption.DealerAccountAsync`). */
  const dealerEmailAccount = (): { connection: Connection; account: SendGridAccountFixture; key: string } | Response => {
    const c = groupEmailConnection();
    if (c?.ownership !== "Dealer") return refused("dealer-connection-missing");
    const ref = configText(c, "verifiedAccountRef");
    const entry = Object.entries(sendGridAccounts).find(([, a]) => a.userId === ref);
    if (c.secretVersion < 1 || ref === undefined || entry === undefined) return refused("dealer-keys-not-verified");
    const region = configOf(c)["region"];
    if (region !== undefined && region !== null && (typeof region !== "string" || !["global", "eu"].includes(region.toLowerCase()))) return refused("connection-config-invalid");
    return { connection: c, account: entry[1], key: entry[0] };
  };
  /** The account an own-domain action works in: the dealer's own (bring-your-own) or the platform subuser (managed). */
  const domainAccount = (): Response | undefined => {
    if (emailDealerOwned()) {
      const account = dealerEmailAccount();
      return account instanceof Response ? account : undefined;
    }
    const c = groupEmailConnection();
    return c?.ownership === "Platform" && configText(c, "subuser") !== undefined ? undefined : outOfOrder("subuser");
  };
  const domainOf = (rooftopId: string | null) => {
    const requested = row(domainTrack(rooftopId), rooftopId, "domain-requested");
    return requested?.status === "Done" && requested.providerRef !== null ? requested.providerRef : undefined;
  };
  const stepProblem = (track: Track, rooftopId: string | null, step: string, action: string) => {
    const r = row(track, rooftopId, step);
    return { step: { action, rooftopId, step, status: r?.status ?? null, providerRef: r?.providerRef ?? null, lastError: r?.lastError ?? null } };
  };
  /** A failure of a verify: on a verified domain it stays Done with the code (never a demotion). */
  const verifyFailed = (rooftopId: string | null, wasDone: boolean, status: StepStatus, code: string, httpStatus: number) => {
    const track = domainTrack(rooftopId);
    const target = wasDone ? "Done" : status;
    const current = row(track, rooftopId, "domain-verified");
    // A check that leaves the row as it was is not saved at all (EF writes, and stamps, only a changed row).
    if (current?.status !== target || current.lastError !== code) {
      put({ track, rooftopId, step: "domain-verified", status: target, lastError: code, updatedBy: "sendgrid-provisioning" });
    }
    const extra = { reasonCode: code, ...stepProblem(track, rooftopId, "domain-verified", "own-domain-verify") };
    return httpStatus === 503
      ? problemResponse(503, "provisioning-failed", "The provider is unavailable.", extra)
      : problemResponse(409, "provisioning-failed", "The action could not run.", extra);
  };
  const webhookHostsOf = (hooks: readonly SendGridWebhookFixture[]) =>
    [...new Set(hooks.flatMap((w) => (w.host === null ? [] : [w.host])))].map((host) => ({ host, ours: host === fakeWebhookHost }));

  const handlers: HttpHandler[] = [
    http.get(base, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "");
      readCount += 1;
      const override = overrides.get("");
      if (override !== undefined) return await override();
      return HttpResponse.json(overview(), { headers: { Date: now().toUTCString() } });
    }),
    http.put(`${base}/business-profile`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "business-profile")) ?? {}) as Body;
      const override = overrides.get("business-profile");
      if (override !== undefined) return await override();
      const problem = validateProfile(body);
      if (problem !== undefined) return problem;
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      if (status("SmsBrand", rooftopId, "business-profile") === "WaitingOnProvider") {
        return refused("business-profile-in-review", { title: "The business profile is under review." });
      }
      const ifMatch = request.headers.get("If-Match");
      const current = profiles.get(rooftopId ?? "");
      if (current === undefined && ifMatch !== null) return stale();
      if (current !== undefined && ifMatch === null) return required();
      if (current !== undefined && ifMatch !== quoted(current)) return stale();
      if (row("SmsBrand", rooftopId, "business-profile") === undefined) put({ track: "SmsBrand", rooftopId, step: "business-profile", status: "NotStarted" });
      const version = nextVersion();
      profiles.set(rooftopId ?? "", version);
      return HttpResponse.json({ rooftopId, hasProfile: true, rowVersion: version }, { headers: { ETag: quoted(version) } });
    }),
    http.get(`${base}/sms/campaign-text`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "sms/campaign-text");
      const rooftopId = new URL(request.url).searchParams.get("rooftopId");
      const brand = options.brandName ?? "Example Brand";
      return HttpResponse.json({ rooftopId, optInDescription: `${brand} collects SMS consent directly from its own customers.` });
    }),
    http.put(`${base}/sms/campaign/throughput`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "sms/campaign/throughput")) ?? {}) as Body;
      const override = overrides.get("sms/campaign/throughput");
      if (override !== undefined) return await override();
      const perMinute = body["throughputPerMinute"];
      if (typeof perMinute !== "number" || !Number.isInteger(perMinute) || perMinute < 1 || perMinute > 6000) {
        return invalid("throughputPerMinute", "Must be a whole number from 1 to 6000.");
      }
      const rooftopId = rooftopOf(body);
      const campaign = row("SmsBrand", rooftopId, "campaign");
      if (campaign === undefined) return outOfOrder("campaign", null);
      const ifMatch = request.headers.get("If-Match");
      if (ifMatch === null) return required();
      if (ifMatch !== quoted(campaign.rowVersion)) return stale();
      put({ track: "SmsBrand", rooftopId, step: "campaign", status: campaign.status, lastError: campaign.lastError, updatedAt: campaign.updatedAt, throughputPerMinute: perMinute });
      const saved = row("SmsBrand", rooftopId, "campaign");
      return HttpResponse.json(
        { id: saved?.id, rooftopId, throughputPerMinute: perMinute, rowVersion: saved?.rowVersion },
        { headers: { ETag: quoted(saved?.rowVersion ?? "") } },
      );
    }),
    http.post(`${base}/sms-brand/:rooftopId/revert`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const rooftopId = String(params["rooftopId"]);
      const body = ((await record(request, "revert")) ?? {}) as Body;
      const override = overrides.get("revert");
      if (override !== undefined) return await override();
      if (text(body["reason"]) === "") return invalid("reason", "Required to revert a brand unit.");
      if (!storeIds().includes(rooftopId)) return notFound();
      const unitRows = [...rows.values()].filter((r) => r.track === "SmsBrand" && r.rooftopId === rooftopId);
      const brand = unitRows.find((r) => r.step === "brand");
      if (brand?.status === "Done") return problemResponse(409, "onboarding-brand-registered", "The rooftop's brand is registered.");
      if (brand?.status === "InProgress" || brand?.status === "WaitingOnProvider") {
        return problemResponse(409, "onboarding-brand-submitted", "The rooftop's brand unit holds provider objects.", { reasonCode: "brand-in-progress" });
      }
      if (unitRows.some((r) => r.providerRef !== null) || unitConnection(rooftopId) !== undefined) {
        return problemResponse(409, "onboarding-brand-submitted", "The rooftop's brand unit holds provider objects.", { reasonCode: "provider-objects-exist" });
      }
      const anchor = unitRows.find((r) => r.step === "business-profile") ?? unitRows[0];
      const ifMatch = request.headers.get("If-Match");
      if (anchor === undefined && ifMatch !== null) return stale();
      if (anchor !== undefined && ifMatch === null) return required();
      if (anchor !== undefined && ifMatch !== quoted(anchor.rowVersion)) return stale();
      for (const r of unitRows) rows.delete(keyOf(r.track, r.rooftopId, r.step));
      profiles.delete(rooftopId);
      return new HttpResponse(null, { status: 204 });
    }),
    action("sms/subaccount", (body) => {
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      if (rooftopId !== null && !profiles.has(rooftopId)) return refused("not-a-brand-unit");
      // Reused only with its subaccount and secret (the server's rule); otherwise a new one is made.
      const found = unitConnection(rooftopId);
      const usable = (c: Connection) => {
        const config = c.config as { subaccountSid?: unknown } | null;
        return typeof config?.subaccountSid === "string" && config.subaccountSid !== "" && c.secretVersion > 0;
      };
      const existing = found !== undefined && usable(found) ? found : undefined;
      if (existing === undefined && rooftopId !== null && entitled("sms.separateSubaccount", rooftopId) !== "true" && unitConnection(null) === undefined) {
        return outOfOrder("subaccount", "subaccount-missing");
      }
      if (existing !== undefined) return HttpResponse.json({ action: "subaccount", rooftopId, step: null, status: existing.status, providerRef: null, lastError: existing.lastError, connectionId: existing.id });
      const created = connection("Sms", {
        id: `00000000-0000-4000-8000-0000000c${String(connections.length + 10).padStart(4, "0")}`,
        rooftopId,
        config: { subaccountSid: `test-subaccount-${String(connections.length + 1)}`, region: "Us1" },
      });
      connections = [...connections, created];
      return HttpResponse.json({ action: "subaccount", rooftopId, step: null, status: "Active", providerRef: null, lastError: null, connectionId: created.id });
    }),
    action("sms/business-profile", async (body) => {
      const businessTypes = ["Limited Liability Corporation", "Corporation", "Partnership", "Sole Proprietorship", "Co-operative", "Non-profit Corporation"];
      if (text(body["businessType"]) !== "" && !businessTypes.includes(text(body["businessType"]))) return invalid("businessType", "Must be one of the business types.");
      const withProfile = ["legalName", "ein", "address", "contact", "website"].some((field) => body[field] !== undefined && body[field] !== null);
      if (withProfile) {
        const problem = validateProfile(body);
        if (problem !== undefined) return problem;
      }
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      if (unitConnection(rooftopId) === undefined) return outOfOrder("subaccount", "subaccount-missing");
      const current = status("SmsBrand", rooftopId, "business-profile");
      if (!withProfile && (current === "Done" || current === "WaitingOnProvider")) return view("business-profile", rooftopId, "SmsBrand", "business-profile");
      const stepExtension = () => {
        const r = row("SmsBrand", rooftopId, "business-profile");
        return { step: { action: "business-profile", rooftopId, step: "business-profile", status: r?.status ?? null, providerRef: r?.providerRef ?? null, lastError: r?.lastError ?? null } };
      };
      if (withProfile && current === "Done") return refused("business-profile-approved", stepExtension());
      if (withProfile && current === "WaitingOnProvider") return refused("business-profile-in-review", stepExtension());
      if (withProfile) {
        const ifMatch = currentRequest?.headers.get("If-Match") ?? null;
        const stored = profiles.get(rooftopId ?? "");
        if (stored === undefined && ifMatch !== null) return stale();
        if (stored !== undefined && ifMatch === null) return required();
        if (stored !== undefined && ifMatch !== quoted(stored)) return stale();
        if (row("SmsBrand", rooftopId, "business-profile") === undefined) put({ track: "SmsBrand", rooftopId, step: "business-profile", status: "NotStarted" });
        profiles.set(rooftopId ?? "", nextVersion());
      }
      if (!profiles.has(rooftopId ?? "")) return refused("onboarding-profile-missing");
      await act("SmsBrand", rooftopId, "business-profile", { status: "WaitingOnProvider", providerRef: "test-profile-1" });
      return view("business-profile", rooftopId, "SmsBrand", "business-profile");
    }),
    action("sms/brand", async (body) => {
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      if (unitConnection(rooftopId) === undefined) return outOfOrder("subaccount", "subaccount-missing");
      if (status("SmsBrand", rooftopId, "business-profile") !== "Done") return outOfOrder("business-profile");
      const current = status("SmsBrand", rooftopId, "brand");
      if (current === "Done" || current === "WaitingOnProvider") return view("brand", rooftopId, "SmsBrand", "brand");
      const companyType = text(body["companyType"]) === "" ? "private" : text(body["companyType"]).toLowerCase();
      if (!["private", "public", "non-profit", "government"].includes(companyType)) return invalid("companyType", "Not valid.");
      if (companyType === "public" && text(body["stockExchange"]) === "") return invalid("stockExchange", "Not valid.");
      if (companyType === "public" && text(body["stockTicker"]) === "") return invalid("stockTicker", "Not valid.");
      await act("SmsBrand", rooftopId, "brand", { status: "WaitingOnProvider", providerRef: "test-brand-1" });
      return view("brand", rooftopId, "SmsBrand", "brand");
    }),
    action("sms/campaign", async (body) => {
      const rooftopId = rooftopOf(body);
      const useCase = text(body["useCase"]).toUpperCase();
      if (!["MIXED", "MARKETING", "CUSTOMER_CARE", "ACCOUNT_NOTIFICATION", "LOW_VOLUME", "DELIVERY_NOTIFICATION"].includes(useCase)) return invalid("useCase", "Not valid.");
      const samples = Array.isArray(body["sampleMessages"]) ? (body["sampleMessages"] as unknown[]).map(text) : [];
      if (samples.length < 2 || samples.length > 5 || samples.some((s) => s.length < 20 || s.length > 1024 || controlCharacters.test(s))) {
        return invalid("sampleMessages", "Not valid.");
      }
      if (!knownStore(rooftopId)) return notFound();
      if (rooftopId !== null && ownBrandOf(rooftopId) === null) {
        return refused(entitled("sms.campaignPerRooftop", rooftopId) === "true" ? "campaign-per-rooftop-not-supported" : "not-a-brand-unit");
      }
      if (unitConnection(rooftopId) === undefined) return outOfOrder("subaccount", "subaccount-missing");
      if (status("SmsBrand", rooftopId, "brand") !== "Done") return outOfOrder("brand");
      const current = status("SmsBrand", rooftopId, "campaign");
      if (current === "Done" || current === "WaitingOnProvider") return view("campaign", rooftopId, "SmsBrand", "campaign");
      if ((row("SmsBrand", rooftopId, "brand")?.providerRef ?? null) === null) return refused("brand-not-registered");
      const brand = (options.brandName ?? "Example Brand").toLowerCase();
      if (samples.some((s) => !s.toLowerCase().includes(brand))) return invalid("sampleMessages", "sample-must-name-brand");
      put({ track: "SmsBrand", rooftopId, step: "messaging-service", status: "InProgress", providerRef: "test-service-1" });
      await act("SmsBrand", rooftopId, "campaign", { status: "WaitingOnProvider", providerRef: "test-campaign-1" });
      return view("campaign", rooftopId, "SmsBrand", "campaign");
    }),
    action("sms/messaging-service", async (body) => {
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      if (unitConnection(rooftopId) === undefined) return outOfOrder("subaccount", "subaccount-missing");
      if (status("SmsBrand", rooftopId, "campaign") !== "Done") return outOfOrder("campaign");
      await act("SmsBrand", rooftopId, "messaging-service", { status: "Done", providerRef: "test-service-1" });
      return view("messaging-service", rooftopId, "SmsBrand", "messaging-service");
    }),
    action("sms/number", async (body) => {
      const rooftopId = rooftopOf(body);
      if (rooftopId === null) return invalid("rooftopId", "Required.");
      const areaCode = body["areaCode"];
      if (areaCode !== undefined && areaCode !== null && !/^[2-9]\d{2}$/.test(text(areaCode))) return invalid("areaCode", "Not valid.");
      if (!knownStore(rooftopId)) return notFound();
      const brandUnit = ownBrandOf(rooftopId);
      if (status("SmsBrand", brandUnit, "messaging-service") !== "Done") return outOfOrder("messaging-service");
      if (unitConnection(brandUnit) === undefined) return outOfOrder("subaccount", "subaccount-missing");
      const limit = Number(limitFor("sms.numbersPerRooftop", rooftopId, "1"));
      // The store's senders (numbers bought), as the server counts them against `sms.numbersPerRooftop`.
      const stepDone = status("SmsRooftop", rooftopId, "number") === "Done";
      const bought = senders.get(rooftopId) ?? (stepDone ? 1 : 0);
      if (bought >= limit) return refused("numbers-per-rooftop-exceeded");
      numberCount += 1;
      senders.set(rooftopId, bought + 1);
      const phone = `+1555010${String(numberCount).padStart(4, "0")}`;
      // A further number for a Done step leaves the step as it is (the server does not rewrite it).
      if (!stepDone) await act("SmsRooftop", rooftopId, "number", { status: "Done", providerRef: `test-number-${String(numberCount).padStart(4, "0")}` });
      return view("number", rooftopId, "SmsRooftop", "number", { number: phone });
    }),
    action("sms/test-send", (body) => {
      const rooftopId = rooftopOf(body);
      if (rooftopId === null) return invalid("rooftopId", "Required.");
      const to = text(body["to"]).replace(/[\s().-]/g, "");
      const point = /^\+1\d{10}$/.test(to) ? to : /^\d{10}$/.test(to) ? `+1${to}` : undefined;
      if (point === undefined) return invalid("to", "Not valid.");
      if (!knownStore(rooftopId)) return notFound();
      const brandUnit = ownBrandOf(rooftopId);
      const blocking = serverSteps.SmsBrand.find((s) => status("SmsBrand", brandUnit, s) !== "Done");
      if (blocking !== undefined) return outOfOrder(blocking);
      if (status("SmsRooftop", rooftopId, "number") !== "Done") return outOfOrder("number");
      const optedIn = (options.optedInNumbers ?? []).includes(point);
      if (!optedIn && !(options.numbersWithoutConsent ?? []).includes(point)) return refused("test-send-no-customer");
      if (options.noSenderAddress === true) return refused("no-sender-address");
      if (!optedIn) return refused("sms-no-optin");
      if (options.quietHours === true) return refused("quiet-hours");
      // A re-run on a live store's Done step keeps it Done and follows the new text (test-send-pending); otherwise it waits.
      const live = status("SmsRooftop", rooftopId, "test-send") === "Done" && status("SmsRooftop", rooftopId, "live") === "Done";
      put({
        track: "SmsRooftop",
        rooftopId,
        step: "test-send",
        status: live ? "Done" : "WaitingOnProvider",
        lastError: live ? "test-send-pending" : null,
        providerRef: "00000000-0000-4000-8000-0000000b0001",
      });
      return view("test-send", rooftopId, "SmsRooftop", "test-send", { messageId: "00000000-0000-4000-8000-0000000b0001" });
    }),
    // ---- email (OpsOnboardingEndpoints /email/*, SendGridProvisioning) ----
    action("email/subuser", async () => {
      // A group connection that holds a key already: the step is made Done and the connection answered (no SendGrid call).
      const existing = groupEmailConnection();
      if (existing !== undefined && existing.secretVersion > 0) {
        if (status("EmailGroup", null, "subuser") !== "Done") put({ track: "EmailGroup", step: "subuser", status: "Done", providerRef: configText(existing, "subuser") ?? null, updatedBy: "sendgrid-provisioning" });
        return view("subuser", null, "EmailGroup", "subuser", { connectionId: existing.id });
      }
      const subuser = `dd${tenantId.replace(/-/g, "")}`;
      connectionCount += 1;
      const created = connection("Email", {
        id: `00000000-0000-4000-8000-0000000e${String(connectionCount).padStart(4, "0")}`,
        config: { subuser, region: "Global" },
        status: "Active",
        secretVersion: 1,
        createdAt: now().toISOString(),
        rowVersion: nextVersion(),
      });
      await act("EmailGroup", null, "subuser", { status: "Done", providerRef: subuser });
      connections = [...connections, created];
      return view("subuser", null, "EmailGroup", "subuser", { connectionId: created.id });
    }),
    action("email/subdomain", async () => {
      const c = groupEmailConnection();
      if (status("EmailGroup", null, "subuser") !== "Done" || c?.ownership !== "Platform") return outOfOrder("subuser");
      // A re-run of a Done step re-provisions (records, webhook, From addresses) and stays Done; a first run validates at once or waits.
      if (status("EmailGroup", null, "subdomain") === "Done") {
        put({ track: "EmailGroup", step: "subdomain", status: "Done", lastError: null, providerRef: "test-domain-auth-1", updatedBy: "sendgrid-provisioning" });
        return view("subdomain", null, "EmailGroup", "subdomain");
      }
      await act("EmailGroup", null, "subdomain", { status: options.subdomainWaits === true ? "WaitingOnProvider" : "Done", providerRef: "test-domain-auth-1" });
      return view("subdomain", null, "EmailGroup", "subdomain");
    }),
    action("email/test-send", (body) => {
      const rooftopId = rooftopOf(body) ?? "";
      const to = emailPoint(body["to"]) ?? "";
      const dealerOwnedEmail = emailDealerOwned();
      if (dealerOwnedEmail && !emailConnected()) return refused("sendgrid-not-connected");
      for (const step of ["subuser", "subdomain"]) if (status("EmailGroup", null, step) !== "Done") return outOfOrder(step);
      if (groupEmailConnection() === undefined) return outOfOrder("subuser");
      if (!(options.emailCustomers ?? []).map((a) => a.toLowerCase()).includes(to)) return refused("test-send-no-customer");
      if (dealerOwnedEmail && !ownDomainOf(rooftopId)) return refused("own-domain-required");
      if ((options.storesWithoutEmailIntake ?? []).includes(rooftopId)) return refused("no-sender-address");
      if ((options.emailOptedOut ?? []).map((a) => a.toLowerCase()).includes(to)) return refused("email-opted-out");
      if ((options.emailUndeliverable ?? []).map((a) => a.toLowerCase()).includes(to)) return refused("email-undeliverable");
      // The group's step: a re-run on a Done step stays Done only while the chosen store is live; otherwise it waits again.
      const keep = status("EmailGroup", null, "test-send") === "Done" && emailLive(rooftopId);
      const messageId = "00000000-0000-4000-8000-0000000b0101";
      put({ track: "EmailGroup", step: "test-send", status: keep ? "Done" : "WaitingOnProvider", lastError: keep ? "test-send-pending" : null, providerRef: messageId, updatedBy: fakeOperatorId });
      const saved = row("EmailGroup", null, "test-send");
      return HttpResponse.json({ action: "test-send", rooftopId, step: "test-send", status: saved?.status ?? null, providerRef: saved?.providerRef ?? null, lastError: saved?.lastError ?? null, messageId });
    }),
    action("email/own-domain", async (body) => {
      const rooftopId = rooftopOf(body);
      const domain = normalizeDomain(body["domain"]) ?? "";
      const track = domainTrack(rooftopId);
      if (emailDealerOwned() && !emailConnected()) return refused("sendgrid-not-connected");
      if (status("EmailGroup", null, "subuser") !== "Done") return outOfOrder("subuser");
      const accountProblem = domainAccount();
      if (accountProblem !== undefined) return accountProblem;
      if (status("EmailGroup", null, "subdomain") !== "Done") return outOfOrder("subdomain", "subdomain-required");
      if (status(track, rooftopId, "domain-verified") === "Done") {
        if (row(track, rooftopId, "domain-requested")?.providerRef !== domain) return refused("own-domain-already-verified");
        // The verified domain asked again: its records, read back; no step is touched.
        return view("own-domain", rooftopId, track, "live", { dnsRecords: recordViews(domain) });
      }
      // Another domain before verification re-points the unit (the first one's authentication stays in SendGrid); the last check's
      // result stays on domain-verified until the next check.
      await act(track, rooftopId, "domain-requested", { status: "Done", providerRef: domain });
      return view("own-domain", rooftopId, track, "domain-requested", { dnsRecords: recordViews(domain) });
    }),
    action("email/own-domain/verify", async (body) => {
      const rooftopId = rooftopOf(body);
      const track = domainTrack(rooftopId);
      if (emailDealerOwned() && !emailConnected()) return refused("sendgrid-not-connected");
      const accountProblem = domainAccount();
      if (accountProblem !== undefined) return accountProblem;
      if (status("EmailGroup", null, "subdomain") !== "Done") return outOfOrder("subdomain", "subdomain-required");
      const domain = domainOf(rooftopId);
      if (domain === undefined) return outOfOrder("domain-requested");
      const wasDone = status(track, rooftopId, "domain-verified") === "Done";
      // The server writes nothing on domain-verified until it has the check's result.
      if (gate !== undefined) await gate;
      if (!recordsOf(domain).every((r) => published.has(r.host))) return verifyFailed(rooftopId, wasDone, "ActionRequired", "domain-not-verified", 409);
      if (dmarcDown) return verifyFailed(rooftopId, wasDone, "InProgress", "dmarc-lookup-unavailable", 503);
      if (!dmarc.has(domain)) return verifyFailed(rooftopId, wasDone, "ActionRequired", "dmarc-missing", 409);
      put({ track, rooftopId, step: "domain-verified", status: "Done", lastError: null, providerRef: "test-domain-auth-2", updatedBy: "sendgrid-provisioning" });
      put({ track, rooftopId, step: "live", status: "Done", lastError: null, updatedBy: "sendgrid-provisioning" });
      return view("own-domain-verify", rooftopId, track, "live");
    }),
    // ---- bring-your-own SendGrid (OpsAdoptionEndpoints /email/adopt, SendGridAdoption.ConnectAsync) ----
    action("email/adopt", (body) => {
      const account = dealerEmailAccount();
      if (account instanceof Response) return account;
      const region = configOf(account.connection)["region"];
      if (typeof region === "string" && region.toLowerCase() !== "global") return refused("sendgrid-region-not-supported");
      const subuser = row("EmailGroup", null, "subuser");
      if (subuser?.status === "Done" && (!subuser.adopted || subuser.providerRef !== account.account.userId)) return refused("mode-switch-not-supported");
      if (sendGridKeyRejected) {
        replaceConnection(account.connection.id, (c) => ({ ...c, status: c.status === "Active" ? "AuthFailed" : c.status, lastError: "sendgrid-auth-failed" }));
        return problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "sendgrid-auth-failed" });
      }
      const hooks = (account.account.webhooks ??= []);
      const max = account.account.maxWebhooks ?? 1;
      const recorded = configText(account.connection, "eventWebhookId");
      const replace = body["replaceWebhook"] === true;
      let target = hooks.find((w) => w.id === recorded) ?? hooks.find((w) => w.host === fakeWebhookHost && w.of !== "another");
      if (target === undefined && hooks.length >= max) {
        const hosts = webhookHostsOf(hooks);
        if (hooks.length > 1) {
          return problemResponse(409, "provisioning-failed", "The action could not run.", {
            detail: `The SendGrid account already has the ${String(hooks.length)} event webhooks its plan allows${hosts.length > 0 ? `, sending to ${hosts.map((h) => h.host).join(", ")}` : ""}. Remove one in SendGrid, then connect again.`,
            reasonCode: "webhook-limit-reached",
            webhookHosts: hosts,
          });
        }
        if (hosts.length > 0 && !replace) {
          return problemResponse(409, "provisioning-failed", "The action could not run.", {
            detail: `The SendGrid account's event webhook already sends to ${hosts.map((h) => h.host).join(", ")}. Its plan allows one webhook, so connecting replaces it; send replaceWebhook: true to go ahead.`,
            reasonCode: "webhooks-would-be-replaced",
            webhookHosts: hosts,
          });
        }
        target = hooks[0];
      }
      if (target !== undefined && !replace && target.host === fakeWebhookHost && target.of === "another") {
        return problemResponse(409, "provisioning-failed", "The action could not run.", {
          detail: `The SendGrid account's event webhook already sends to ${fakeWebhookHost}. Connecting replaces it; send replaceWebhook: true to go ahead.`,
          reasonCode: "webhooks-would-be-replaced",
          webhookHosts: [{ host: fakeWebhookHost, ours: true }],
        });
      }
      if (target === undefined) {
        if (account.account.refuseWebhookCreate === true) return problemResponse(422, "provisioning-failed", "The provider refused the request.", { reasonCode: "sendgrid-webhook-create-forbidden" });
        webhookCount += 1;
        target = { id: `test-webhook-${String(webhookCount)}`, host: null };
        hooks.push(target);
      }
      // The only change in the dealer's account: our webhook, on this connection's address.
      target.host = fakeWebhookHost;
      target.of = "this";
      const webhookId = target.id;
      replaceConnection(account.connection.id, (c) => ({ ...c, config: { ...configOf(c), eventWebhookId: webhookId } }));
      put({ track: "EmailGroup", step: "subuser", status: "Done", lastError: null, adopted: true, providerRef: account.account.userId, updatedBy: fakeOperatorId });
      put({ track: "EmailGroup", step: "subdomain", status: "Done", lastError: null, adopted: true, providerRef: webhookId, updatedBy: fakeOperatorId });
      return view("adopt", null, "EmailGroup", "subdomain", { connectionId: account.connection.id });
    }),
    http.get(`${base}/email/own-domain`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "email/own-domain");
      const override = overrides.get("email/own-domain:get");
      if (override !== undefined) return await override();
      const rooftopId = new URL(request.url).searchParams.get("rooftopId");
      if (!knownStore(rooftopId)) return notFound();
      if (emailDealerOwned() && !emailConnected()) return refused("sendgrid-not-connected");
      const accountProblem = domainAccount();
      if (accountProblem !== undefined) return accountProblem;
      const domain = domainOf(rooftopId);
      if (domain === undefined) return outOfOrder("domain-requested");
      if (emailDealerOwned() && sendGridKeyRejected) return problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "sendgrid-auth-failed" });
      return HttpResponse.json({ rooftopId, domain, dnsRecords: recordViews(domain) });
    }),
    // ---- connections (OpsConnectionEndpoints, ProviderConnectionService) ----
    http.post("/ops/tenants/:tenantId/connections", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "connections")) ?? {}) as Body;
      const override = overrides.get("connections");
      if (override !== undefined) return await override();
      const provider = text(body["provider"]);
      const channel = text(body["channel"]);
      const ownership = body["ownership"] === undefined || body["ownership"] === null ? "Platform" : text(body["ownership"]);
      if (provider !== "Twilio" && provider !== "SendGrid") return invalid("provider", "Must be Twilio or SendGrid.");
      if (channel !== "Sms" && channel !== "Email") return invalid("channel", "Must be Sms or Email.");
      if (ownership !== "Platform" && ownership !== "Dealer") return invalid("ownership", "Must be Platform or Dealer.");
      if ((provider === "Twilio") !== (channel === "Sms")) return invalid("channel", `A ${provider} connection serves ${provider === "Twilio" ? "Sms" : "Email"}.`);
      const config = body["config"] ?? {};
      if (typeof config !== "object" || Array.isArray(config)) return invalid("config", "Must be a JSON object.");
      const configRecord = config as Record<string, unknown>;
      if (Object.keys(configRecord).some((key) => /secret|token|password|passwd|pwd|api[_-]?key|credential|private[_-]?key/i.test(key))) {
        return invalid("config", "A key looks like a secret. Credentials are set with PUT .../secret, never in config.");
      }
      if ("verifiedAccountRef" in configRecord) return invalid("config.verifiedAccountRef", "Set by key verification, never in config.");
      const accountSid = typeof configRecord["accountSid"] === "string" ? configRecord["accountSid"].trim() : "";
      if (ownership === "Dealer" && provider === "Twilio" && !(accountSid.length >= 2 && isSid(accountSid))) {
        return invalid("config.accountSid", "Required for a dealer-owned Twilio connection: the dealer's account SID (letters and digits).");
      }
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      const entitledOwn = entitled(channel === "Sms" ? "sms.dealerOwnedAccount" : "email.dealerOwnedAccount", null) === "true";
      const otherKind = connections.some((c) => c.channel === channel && c.ownership !== ownership && c.status !== "Disabled");
      if (entitledOwn !== (ownership === "Dealer") || otherKind) return conflict("account-mode-mismatch", "The connection's ownership does not match the channel's account mode.");
      connectionCount += 1;
      const created = connection(channel, {
        id: `00000000-0000-4000-8000-0000000e${String(connectionCount).padStart(4, "0")}`,
        rooftopId,
        provider,
        ownership,
        config: configRecord,
        status: "Draft",
        secretVersion: 0,
        createdAt: now().toISOString(),
        rowVersion: nextVersion(),
        providerHandlesStopReply: provider === "Twilio" ? configRecord["providerHandlesStopReply"] === true : null,
      });
      connections = [...connections, created];
      // The webhook route key is shown once, in this answer only (obviously fake here).
      return HttpResponse.json({ ...created, webhookRouteKey: "fake-route-key-shown-once-0001" }, { status: 201, headers: etagHeader(created) });
    }),
    http.put("/ops/tenants/:tenantId/connections/:connectionId/secret", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "secret")) ?? {}) as Body;
      const override = overrides.get("secret");
      if (override !== undefined) return await override();
      const credentials = body["credentials"];
      if (typeof credentials !== "object" || credentials === null) return invalid("credentials", "Required.");
      const ifMatch = request.headers.get("If-Match");
      if (ifMatch === null) return required();
      if (!/^"[^"]+"$/.test(ifMatch)) return stale();
      const current = connections.find((c) => c.id === String(params["connectionId"]));
      if (current === undefined) return problemResponse(404, "not-found", "No such connection.");
      const creds = credentials as Record<string, unknown>;
      const twilio = current.provider === "Twilio";
      const fields: [string, boolean][] = [["twilioAuthToken", true], ["twilioApiKeySid", true], ["twilioApiKeySecret", true], ["sendGridApiKey", false]];
      for (const [name, forTwilio] of fields) {
        const value = creds[name];
        if (value === undefined || value === null) continue;
        if (forTwilio !== twilio) return invalid(`credentials.${name}`, `Not used by a ${current.provider} connection.`);
        if (typeof value !== "string" || value.trim() === "") return invalid(`credentials.${name}`, "Must not be blank.");
        if (value.length > 512) return invalid(`credentials.${name}`, "At most 512 characters.");
        if (value !== value.trim() || controlCharacters.test(value)) return invalid(`credentials.${name}`, "Must not contain control characters or start or end with whitespace.");
      }
      const has = (name: string) => creds[name] !== undefined && creds[name] !== null;
      if (twilio && !has("twilioAuthToken")) return invalid("credentials.twilioAuthToken", "Required: Twilio signs webhooks with the auth token, even when sends use an API key.");
      if (twilio && has("twilioApiKeySid") !== has("twilioApiKeySecret")) {
        return invalid(has("twilioApiKeySid") ? "credentials.twilioApiKeySecret" : "credentials.twilioApiKeySid", "The API key SID and secret go together.");
      }
      if (!twilio && !has("sendGridApiKey")) return invalid("credentials.sendGridApiKey", "Required.");
      if (ifMatch !== quoted(current.rowVersion)) return stale();
      const primary = String(twilio ? creds["twilioAuthToken"] : creds["sendGridApiKey"]);
      const sendGridAccount = twilio ? undefined : sendGridAccounts[primary];
      const store = () =>
        replaceConnection(current.id, (c) => ({
          ...c,
          config:
            c.ownership !== "Dealer"
              ? c.config
              : twilio
                ? { ...configOf(c), verifiedAccountRef: configText(c, "accountSid") }
                : { ...configOf(c), verifiedAccountRef: sendGridAccount?.userId },
          secretVersion: c.secretVersion + 1,
          secretHint: primary.length > 8 ? primary.slice(-4) : "****",
          secretSetAt: now().toISOString(),
          secretSetBy: fakeOperatorId,
          lastVerifiedAt: c.ownership === "Dealer" ? now().toISOString() : c.lastVerifiedAt,
          lastError: null,
          status: c.status === "AuthFailed" ? "Active" : c.status,
        }));
      if (current.ownership !== "Dealer") return new HttpResponse(null, { status: 204, headers: etagHeader(store()) });
      // A dealer's keys are checked with the provider first; a refusal stores nothing, records the code and carries the new ETag.
      const account = accounts[configText(current, "accountSid") ?? ""];
      let refusal = nextKeyRefusal;
      nextKeyRefusal = undefined;
      if (refusal === undefined && !twilio) {
        // SendGrid: the key must be one SendGrid knows (all eight permissions, in the fake); keys of another account than the one
        // verified before are refused.
        const recorded = configText(current, "verifiedAccountRef");
        if (sendGridAccount === undefined) refusal = "sendgrid-auth-failed";
        else if (recorded !== undefined && recorded !== sendGridAccount.userId) refusal = "account-changed";
      }
      if (refusal === undefined && twilio) {
        const keyPair = has("twilioApiKeySid") ? { sid: String(creds["twilioApiKeySid"]), secret: String(creds["twilioApiKeySecret"]) } : undefined;
        if (account === undefined || account.authToken !== primary) refusal = "twilio-auth-failed";
        else if (keyPair !== undefined && (account.apiKey?.sid !== keyPair.sid || account.apiKey.secret !== keyPair.secret)) refusal = "twilio-auth-failed";
      }
      if (refusal === "account-changed") {
        const changed = replaceConnection(current.id, (c) => ({ ...c, lastError: "account-changed" }));
        return problemResponse(409, "conflict", "The keys belong to another provider account than the connection's.", { detail: "account-changed", reasonCode: "account-changed" }, etagHeader(changed));
      }
      if (refusal !== undefined) {
        const code = refusal;
        const changed = replaceConnection(current.id, (c) => ({ ...c, lastError: code }));
        return problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors: { credentials: code } }, etagHeader(changed));
      }
      return new HttpResponse(null, { status: 204, headers: etagHeader(store()) });
    }),
    http.post("/ops/tenants/:tenantId/connections/:connectionId/status", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "connection-status")) ?? {}) as Body;
      const override = overrides.get("connection-status");
      if (override !== undefined) return await override();
      const target = ["Active", "Disabled"].find((v) => v.toLowerCase() === text(body["status"]).toLowerCase());
      if (target === undefined) return invalid("status", "Must be Active or Disabled.");
      if (text(body["reason"]) === "") return invalid("reason", "Required for a status change.");
      if (text(body["reason"]).length > 500) return invalid("reason", "At most 500 characters.");
      const ifMatch = request.headers.get("If-Match");
      if (ifMatch === null) return required();
      const current = connections.find((c) => c.id === String(params["connectionId"]));
      if (current === undefined) return problemResponse(404, "not-found", "No such connection.");
      if (ifMatch !== quoted(current.rowVersion)) return stale();
      if (target === "Active" && current.secretVersion === 0) return invalid("status", "Set the connection's secret before activating it.");
      if (target === "Active" && current.status === "Disabled") {
        const others = connections.filter((c) => c.channel === current.channel && c.id !== current.id && c.status !== "Disabled");
        const mismatch = others.length > 0 ? others.some((c) => c.ownership !== current.ownership) : (entitled(current.channel === "Sms" ? "sms.dealerOwnedAccount" : "email.dealerOwnedAccount", null) === "true") !== (current.ownership === "Dealer");
        if (mismatch) return conflict("account-mode-mismatch", "The connection's ownership does not match the channel's account mode.");
      }
      if (target === "Active" && connections.some((c) => c.id !== current.id && c.channel === current.channel && c.rooftopId === current.rooftopId && c.status === "Active")) {
        return problemResponse(409, "conflict", "Another connection is already active for this rooftop (or the tenant) and channel; disable it first.");
      }
      const saved = current.status === target ? current : replaceConnection(current.id, (c) => ({ ...c, status: target as Connection["status"] }));
      return new HttpResponse(null, { status: 204, headers: etagHeader(saved) });
    }),
    http.post("/ops/tenants/:tenantId/connections/:connectionId/stop-reply", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, "stop-reply")) ?? {}) as Body;
      const override = overrides.get("stop-reply");
      if (override !== undefined) return await override();
      const value = body["providerHandlesStopReply"];
      if (typeof value !== "boolean") return invalid("providerHandlesStopReply", "Required: true or false.");
      if (text(body["reason"]) === "") return invalid("reason", "Required for a change of this setting.");
      if (text(body["reason"]).length > 500) return invalid("reason", "At most 500 characters.");
      const ifMatch = request.headers.get("If-Match");
      if (ifMatch === null) return required();
      const current = connections.find((c) => c.id === String(params["connectionId"]));
      if (current === undefined) return problemResponse(404, "not-found", "No such connection.");
      if (current.provider !== "Twilio") return invalid("providerHandlesStopReply", "Only a Twilio connection has this setting.");
      if (ifMatch !== quoted(current.rowVersion)) return stale();
      if (current.status === "Disabled") return conflict("connection-disabled", "The connection is disabled.");
      if (configOf(current)["providerHandlesStopReply"] === value) return new HttpResponse(null, { status: 204, headers: etagHeader(current) });
      const saved = replaceConnection(current.id, (c) => ({ ...c, config: { ...configOf(c), providerHandlesStopReply: value }, providerHandlesStopReply: value }));
      return new HttpResponse(null, { status: 204, headers: etagHeader(saved) });
    }),
    // ---- bring-your-own adoption (OpsAdoptionEndpoints, TwilioAdoption) ----
    http.get(`${base}/sms/adoption`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "sms/adoption");
      if (listGate !== undefined) await listGate;
      const override = overrides.get("sms/adoption");
      if (override !== undefined) return await override();
      const rooftopId = new URL(request.url).searchParams.get("rooftopId");
      if (!knownStore(rooftopId)) return notFound();
      if (!dealerOwned()) return refused("not-dealer-owned");
      const unit = adoptionUnit(rooftopId);
      if (unit instanceof Response) return unit;
      if (keysRejected) return keysRefusedByTwilio(unit.connection);
      const services = unit.account.services ?? [];
      return HttpResponse.json({
        services: services.map((service) => serviceView(unit.connection, service)),
        truncated: unit.account.truncated === true || services.some((service) => service.numbersTruncated === true),
      });
    }),
    action("sms/adopt-service", (body) => {
      const sid = text(body["messagingServiceSid"]);
      const rooftopId = rooftopOf(body);
      if (!knownStore(rooftopId)) return notFound();
      const serviceStep = row("SmsBrand", rooftopId, "messaging-service");
      if (serviceStep?.status === "Done" && !serviceStep.adopted) return refused("mode-switch-not-supported");
      const unit = adoptionUnit(rooftopId);
      if (unit instanceof Response) return unit;
      const recorded = configText(unit.connection, "messagingServiceSid");
      if (recorded !== undefined && recorded !== sid) return refused("service-already-adopted");
      if (keysRejected) return keysRefusedByTwilio(unit.connection);
      const service = (unit.account.services ?? []).find((x) => x.sid === sid);
      if (service === undefined) return refused("service-not-found");
      if (service.useInboundWebhookOnNumber === true) return refused("inbound-webhook-on-number");
      if (service.inboundMethod !== undefined && service.inboundMethod.toUpperCase() !== "POST") return refused("inbound-method-not-post");
      if (service.campaignStatus !== "VERIFIED" || campaignSidOf(service) === null) return refused("campaign-not-approved");
      if (service.numbers.length === 0) return refused("no-numbers");
      const allDone = ["business-profile", "brand", "campaign", "messaging-service"].every((step) => {
        const r = row("SmsBrand", rooftopId, step);
        return r?.status === "Done" && r.adopted && r.lastError === null;
      });
      if (ownedByThis(service) && recorded === sid && allDone) return view("adopt-service", rooftopId, "SmsBrand", "messaging-service", { connectionId: unit.connection.id });
      if (!ownedByThis(service)) {
        const hosts = replacedHosts(service);
        if (hosts.length > 0 && body["replaceWebhooks"] !== true) {
          return problemResponse(409, "provisioning-failed", "The action could not run.", {
            detail: `The messaging service already sends its webhooks to ${hosts.join(", ")}. Adopting it replaces them; send replaceWebhooks: true to go ahead.`,
            reasonCode: "webhooks-would-be-replaced",
          });
        }
        // The only change made in the dealer's account: the service's two webhook addresses, now this connection's.
        service.inboundHost = fakeWebhookHost;
        service.statusHost = fakeWebhookHost;
        service.inboundOf = "this";
        service.statusOf = "this";
      }
      const campaignSid = campaignSidOf(service) ?? "";
      replaceConnection(unit.connection.id, (c) => ({ ...c, config: { ...configOf(c), messagingServiceSid: sid, campaignSid } }));
      const refs: Record<string, string | null> = { "business-profile": null, brand: null, campaign: campaignSid, "messaging-service": sid };
      for (const [step, providerRef] of Object.entries(refs)) {
        put({ track: "SmsBrand", rooftopId, step, status: "Done", lastError: null, adopted: true, updatedBy: fakeOperatorId, ...(providerRef === null ? {} : { providerRef }) });
      }
      return view("adopt-service", rooftopId, "SmsBrand", "messaging-service", { connectionId: unit.connection.id });
    }),
    action("sms/adopt-number", (body) => {
      const rooftopId = rooftopOf(body);
      const numberSid = text(body["phoneNumberSid"]);
      if (rooftopId === null || !knownStore(rooftopId)) return rooftopId === null ? invalid("rooftopId", "Required.") : notFound();
      const brandUnit = ownBrandOf(rooftopId);
      const serviceStep = row("SmsBrand", brandUnit, "messaging-service");
      if (serviceStep?.status !== "Done" || !serviceStep.adopted) return outOfOrder("messaging-service");
      const unit = adoptionUnit(brandUnit);
      if (unit instanceof Response) return unit;
      const serviceSid = configText(unit.connection, "messagingServiceSid");
      if (serviceSid === undefined) return outOfOrder("messaging-service");
      if (keysRejected) return keysRefusedByTwilio(unit.connection);
      const number = (unit.account.services ?? []).find((x) => x.sid === serviceSid)?.numbers.find((n) => n.sid === numberSid);
      if (number?.e164 == null) return refused("number-not-in-service");
      const holder = assigned.get(number.e164);
      // The store's own sender on this connection: nothing to do. Any other sender with the address (another store, or this store on
      // another connection) is a refusal, as the server's holders check.
      if (holder === rooftopId && assignedConnection.get(number.e164) === unit.connection.id) {
        return view("adopt-number", rooftopId, "SmsRooftop", "number", { connectionId: unit.connection.id, number: number.e164 });
      }
      if (holder !== undefined) return refused("number-assigned-to-another-rooftop");
      const limit = Number(limitFor("sms.numbersPerRooftop", rooftopId, "1"));
      const held = [...assigned.values()].filter((r) => r === rooftopId).length;
      if (held >= limit) return refused("numbers-per-rooftop-exceeded");
      assigned.set(number.e164, rooftopId);
      assignedConnection.set(number.e164, unit.connection.id);
      senders.set(rooftopId, held + 1);
      if (status("SmsRooftop", rooftopId, "number") !== "Done") put({ track: "SmsRooftop", rooftopId, step: "number", status: "Done", providerRef: numberSid, updatedBy: fakeOperatorId });
      return view("adopt-number", rooftopId, "SmsRooftop", "number", { connectionId: unit.connection.id, number: number.e164 });
    }),
    // Registered after the literal routes: the generic step endpoint.
    http.post(`${base}/:track/:step`, async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = ((await record(request, `${String(params["track"])}/${String(params["step"])}`)) ?? {}) as Body;
      const override = overrides.get("step");
      if (override !== undefined) return await override();
      const trackName = String(params["track"]).replace(/-/g, "").toLowerCase();
      const track = tracks.find((t) => t.toLowerCase() === trackName);
      if (track === undefined) return invalid("track", `Must be one of: ${tracks.join(", ")}.`);
      const step = String(params["step"]);
      const index = serverSteps[track].indexOf(step);
      if (index < 0) return invalid("step", `Must be one of: ${serverSteps[track].join(", ")}.`);
      const target = statuses.find((s) => s.toLowerCase() === text(body["status"]).toLowerCase());
      if (target === undefined) return invalid("status", "Must be InProgress, WaitingOnProvider, ActionRequired, Done or Failed.");
      const reason = text(body["reason"]);
      if (reason === "") return invalid("reason", "Required for a step change.");
      if (reason.length > 500) return invalid("reason", "At most 500 characters.");
      if (text(body["note"]).length > 500) return invalid("note", "At most 500 characters.");
      if (!manualSteps.has(`${track}/${step}`) && body["providerRef"] !== undefined && body["providerRef"] !== null) {
        return invalid("providerRef", "Not accepted for a step a provisioning action sets.");
      }
      if (!manualSteps.has(`${track}/${step}`) && target !== "InProgress" && target !== "ActionRequired") {
        return problemResponse(409, "onboarding-step-provisioned", "The step is set by provisioning.", { reasonCode: "onboarding-step-provisioned" });
      }
      // A malformed If-Match is refused before the dealer is looked up; then a dealer-owned email sign-off needs a domain of the dealer's
      // own (before the step's store, order and version).
      const sentIfMatch = request.headers.get("If-Match");
      if (sentIfMatch !== null && !/^"[^"]+"$/.test(sentIfMatch)) return stale();
      if (track === "EmailGroup" && step === "live" && target === "Done" && emailDealerOwned()) {
        const ownDomain = trackDone("EmailGroupDomain", null) || storeIds().some((id) => trackDone("EmailRooftopDomain", id));
        if (!ownDomain) return refused("own-domain-required", { title: "The group has no domain of its own live yet." });
      }
      const rooftopId = rooftopOf(body);
      if ((track === "SmsRooftop" || track === "EmailRooftopDomain") && rooftopId === null) return invalid("rooftopId", `Required for the ${track} track.`);
      if ((track === "EmailGroup" || track === "EmailGroupDomain") && rooftopId !== null) return invalid("rooftopId", `The ${track} track is the dealer group's; leave rooftopId out.`);
      if (!knownStore(rooftopId)) return notFound();
      if (target === "Done") {
        const blocking = serverSteps[track].slice(0, index).find((s) => status(track, rooftopId, s) !== "Done");
        if (blocking !== undefined) return outOfOrder(blocking, null);
      }
      const current = row(track, rooftopId, step);
      const ifMatch = request.headers.get("If-Match");
      if (current === undefined && ifMatch !== null) return stale();
      if (current !== undefined && ifMatch === null) return required();
      if (current !== undefined && ifMatch !== quoted(current.rowVersion)) return stale();
      put({ track, rooftopId, step, status: target, lastError: null, updatedBy: fakeOperatorId });
      const saved = row(track, rooftopId, step);
      return HttpResponse.json(
        {
          id: saved?.id,
          track,
          rooftopId,
          step,
          status: target,
          providerRef: saved?.providerRef ?? null,
          lastError: null,
          updatedAt: saved?.updatedAt,
          updatedBy: fakeOperatorId,
          rowVersion: saved?.rowVersion,
        },
        { headers: { ETag: quoted(saved?.rowVersion ?? "") } },
      );
    }),
    http.get("/ops/tenants/:tenantId/connections", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "connections");
      const override = overrides.get("connections-list");
      if (override !== undefined) return await override();
      return HttpResponse.json(connections);
    }),
    http.get("/ops/tenants/:tenantId/entitlements", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      await record(request, "entitlements");
      return HttpResponse.json(options.entitlements ?? []);
    }),
  ];

  return {
    handlers,
    requests,
    reads: () => readCount,
    overview,
    setStep: put,
    connections: () => connections,
    saveProfile: (rooftopId) => {
      if (row("SmsBrand", rooftopId, "business-profile") === undefined) put({ track: "SmsBrand", rooftopId, step: "business-profile", status: "NotStarted" });
      profiles.set(rooftopId ?? "", nextVersion());
    },
    numbersOf: (rooftopId) => senders.get(rooftopId) ?? (status("SmsRooftop", rooftopId, "number") === "Done" ? 1 : 0),
    holdActions: () => {
      let release: () => void = () => undefined;
      gate = new Promise<void>((resolve) => {
        release = resolve;
      });
      return () => {
        gate = undefined;
        release();
      };
    },
    holdAdoptionList: () => {
      let release: () => void = () => undefined;
      listGate = new Promise<void>((resolve) => {
        release = resolve;
      });
      return () => {
        listGate = undefined;
        release();
      };
    },
    twilioAccount: (accountSid) => accounts[accountSid],
    twilioRejectsKeys: () => {
      keysRejected = true;
    },
    refuseNextKeys: (code) => {
      nextKeyRefusal = code;
    },
    assignedNumbers: () => assigned,
    assignNumber: (e164, rooftopId, connectionId) => {
      assigned.set(e164, rooftopId);
      assignedConnection.set(e164, connectionId);
    },
    setConnectionVersion: (id, rowVersion) => {
      connections = connections.map((c) => (c.id === id ? { ...c, rowVersion } : c));
    },
    publishRecords: (domain, hosts) => {
      for (const r of recordsOf(domain)) if (hosts === undefined || hosts.includes(r.host)) published.add(r.host);
    },
    publishDmarc: (domain) => {
      dmarc.add(domain);
    },
    dmarcUnavailable: (unavailable = true) => {
      dmarcDown = unavailable;
    },
    recordsOf,
    sendGridAccount: (apiKey) => sendGridAccounts[apiKey],
    sendGridRejectsKey: () => {
      sendGridKeyRejected = true;
    },
    answerWith: (path, respond) => {
      if (respond === undefined) overrides.delete(path);
      else overrides.set(path, respond);
    },
  };
}

/**
 * For tests that open a dealer's page without being about texting: the texting tab's reads (onboarding, connections, contract
 * limits) answered for any dealer with nothing set up and no contract. Register them before a test's own fakes, so those win.
 */
export function anyDealerOnboarding(): HttpHandler[] {
  return [
    http.get("/ops/tenants/:tenantId/onboarding", () => HttpResponse.json({ tracks: [] })),
    http.get("/ops/tenants/:tenantId/connections", () => HttpResponse.json([])),
    http.get("/ops/tenants/:tenantId/entitlements", () => HttpResponse.json([])),
  ];
}
