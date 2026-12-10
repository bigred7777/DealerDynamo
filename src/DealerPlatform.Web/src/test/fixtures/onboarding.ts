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
}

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
 * - One action per dealer at a time (409 `provisioning-busy` while another runs, as the server's lock); managed actions refused
 *   (409 `account-mode-dealer-owned`) when texting is the dealer's own account (a dealer's connection, or the contract limit with no
 *   connection). An `answerWith` override's provider failure is recorded on the step as the server would (502
 *   `provider-outcome-unknown` / 503 `provider-unavailable`: InProgress with the code; 422 or `twilio-auth-failed`: ActionRequired).
 * - The GET carries a `Date` header from the fake's clock.
 * Simplified on purpose: the order of some validations differs from the server's (a refusal may name another invalid field first);
 * a store is "live" here when its `live` step is Done (the server also needs its brand track Done).
 * Not modelled yet (Tasks 14 and 15): the bring-your-own actions (adopt service, adopt number), the email actions and their
 * `own-domain-required` rule, the messaging service's `webhook-update-failed` re-run, the store revert's AuthFailed connection case.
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
      updatedAt: fixture.updatedAt ?? now().toISOString(),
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
  const ownBrandOf = (storeId: string) => (status("SmsBrand", storeId, "business-profile") === "Done" ? storeId : null);
  const unitConnection = (rooftopId: string | null) =>
    connections.find((c) => c.provider === "Twilio" && c.channel === "Sms" && c.rooftopId === rooftopId && c.status !== "Disabled");
  const view = (action: string, rooftopId: string | null, track: Track, step: string, extra: Record<string, unknown> = {}) => {
    const r = row(track, rooftopId, step);
    return HttpResponse.json({ action, rooftopId, step, status: r?.status ?? null, providerRef: r?.providerRef ?? null, lastError: r?.lastError ?? null, ...extra });
  };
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
  const failureStep: Partial<Record<string, { track: Track; step: string }>> = {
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
    if (code === "provider-outcome-unknown" || code === "provider-unavailable") {
      put({ track: target.track, rooftopId, step: target.step, status: "InProgress", lastError: code, updatedBy: "twilio-provisioning" });
    } else if (response.status === 422 || code === "twilio-auth-failed") {
      put({ track: target.track, rooftopId, step: target.step, status: "ActionRequired", lastError: code, updatedBy: "twilio-provisioning" });
    }
  };
  const managedActions = new Set(["sms/subaccount", "sms/business-profile", "sms/brand", "sms/campaign", "sms/messaging-service", "sms/number"]);
  let running = false;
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
      const early = beforeLock(path, body);
      if (early !== undefined) return early;
      // One action per dealer at a time (the server's application lock).
      if (running) return refused("provisioning-busy");
      running = true;
      currentRequest = request;
      try {
        return await handle(body);
      } finally {
        running = false;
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
      const limit = Number(options.entitlements?.find((e) => e.key === "sms.numbersPerRooftop" && (e.rooftopId === rooftopId || e.rooftopId === null))?.value ?? "1");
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
