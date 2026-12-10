import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { problemResponse } from "../handlers";
import { fakeServerNow } from "./tenants";

export type Entitlement = components["schemas"]["OpsEntitlementView"];
export type RooftopUsage = components["schemas"]["OpsRooftopUsage"];
export type UsageView = components["schemas"]["AdminUsageView"];
export type Connection = components["schemas"]["OpsConnectionView"];
export type ConsentSource = components["schemas"]["OpsThirdPartyConsentSourceView"];
type GrantRequest = components["schemas"]["OpsGrantEntitlementRequest"];
type ReplaceRequest = components["schemas"]["OpsReplaceEntitlementRequest"];
type EndRequest = components["schemas"]["OpsEndEntitlementRequest"];
type CancelRequest = components["schemas"]["OpsCancelEntitlementRequest"];

let sequence = 0;

/** A made-up entitlement id (zero-pattern UUID). */
export function fakeEntitlementId(n: number): string {
  return `00000000-0000-4000-8000-0000000e${String(n).padStart(4, "0")}`;
}

function nextVersion(): string {
  sequence += 1;
  return btoa(`v${String(sequence).padStart(7, "0")}`);
}

/** An entitlement period (state is computed by the fake from its clock). Defaults: the whole group, from 1 Nov 2026, open-ended. */
export function entitlement(overrides: Partial<Entitlement> & { id: string; key: string; value: string }): Entitlement {
  return {
    rooftopId: null,
    effectiveFrom: "2026-11-01T00:00:00Z",
    effectiveTo: null,
    contractRef: "MSA-EXAMPLE-1",
    reason: "Signed order form",
    state: "current",
    rowVersion: nextVersion(),
    ...overrides,
  };
}

/** One channel's usage for a store (or the no-store row): December 2026, blocking at the allowance unless said otherwise. */
export function usage(channel: "Sms" | "Email", units: number, allowance: number | null, options: Partial<UsageView> = {}): UsageView {
  return {
    channel,
    periodStart: "2026-12-01",
    units,
    allowance,
    unlimited: allowance === null,
    blocksAtAllowance: allowance !== null,
    crossed80At: null,
    crossed100At: null,
    ...options,
  };
}

export function connection(channel: "Sms" | "Email", overrides: Partial<Connection> = {}): Connection {
  return {
    id: "00000000-0000-4000-8000-0000000c0001",
    rooftopId: null,
    provider: channel === "Sms" ? "Twilio" : "SendGrid",
    channel,
    ownership: "Platform",
    config: {},
    status: "Active",
    lastVerifiedAt: null,
    lastError: null,
    secretVersion: 1,
    secretHint: null,
    secretSetAt: null,
    secretSetBy: null,
    createdAt: "2026-12-01T12:00:00Z",
    rowVersion: "AAAAAAAAB9A=",
    providerHandlesStopReply: channel === "Sms" ? false : null,
    ...overrides,
  };
}

export function consentSource(n: number): ConsentSource {
  return {
    id: `00000000-0000-4000-8000-0000000f${String(n).padStart(4, "0")}`,
    leadSourceId: `00000000-0000-4000-8000-0000000a${String(n).padStart(4, "0")}`,
    leadSourceName: `Example lead source ${String(n)}`,
    approvedAt: "2026-11-15T12:00:00Z",
    approvedBy: "staff-example",
    reason: "Indemnity on file",
    rowVersion: nextVersion(),
  };
}

export interface FakeLimitsOptions {
  entitlements?: Entitlement[];
  usage?: RooftopUsage[];
  /** The dealer's connections, or "error" to answer the read with a 500. */
  connections?: Connection[] | "error";
  consentSources?: ConsentSource[];
  /** The server's clock (period states, "already ended"). Default `fakeServerNow`. */
  now?: () => Date;
}

export interface WriteRecord {
  kind: "grant" | "replace" | "end" | "cancel";
  entitlementId?: string;
  ifMatch: string | null;
  body: GrantRequest | ReplaceRequest | EndRequest | CancelRequest;
}

export interface FakeLimits {
  handlers: HttpHandler[];
  writes: WriteRecord[];
  entitlements: () => Entitlement[];
  /** How many times the list of entitlements was read. */
  listRequests: () => number;
  /** Someone else adds a period behind the page's back. */
  add: (period: Entitlement) => void;
  /** Someone else changes a period behind the page's back (a new row version). */
  touch: (id: string, change?: Partial<Entitlement>) => void;
  setUsage: (next: RooftopUsage[]) => void;
  /** Answer reads of the list with this instead (for a failed re-read); undefined goes back to the list. */
  answerListWith: (respond: (() => Response) | undefined) => void;
  /** Answer the next writes with this instead of the fake's rules (for 5xx, network failures, refusals). */
  answerWritesWith: (respond: (() => Response | Promise<Response>) | undefined) => void;
}

const overlaps = (aFrom: number, aTo: number | null, bFrom: number, bTo: number | null) => {
  if ((aTo !== null && aTo <= aFrom) || (bTo !== null && bTo <= bFrom)) return false;
  return aFrom < (bTo ?? Infinity) && bFrom < (aTo ?? Infinity);
};

const invalid = (field: string, message: string) =>
  problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors: { [field]: [message] } });

/**
 * A fake of one dealer's contract limit endpoints with the server's rules (OpsSettingsEndpoints, EntitlementService): cancel (If-Match;
 * not started; ends it at its start and extends the period that ended there back over it; 200 `{cancelled, extended}`), list (state by
 * the fake's clock), grant (no If-Match; 409 `entitlement-overlap`), replace (If-Match of the replaced period, quoted: 428 / 412;
 * start strictly inside the period; 201 with the new period and its ETag; the old one ends at the start), end (If-Match: 428 /
 * 412; end within the period; 204). Plus usage, connections and approved lead sources as given. Values are checked by kind
 * (true/false, whole numbers 0 or more); contract reference 1 to 100 and reason 1 to 500 characters after trimming.
 */
export function fakeLimits(tenantId: string, options: FakeLimitsOptions = {}): FakeLimits {
  const now = options.now ?? (() => fakeServerNow);
  let rows = [...(options.entitlements ?? [])];
  let usageRows = options.usage ?? [];
  let override: (() => Response | Promise<Response>) | undefined;
  let listOverride: (() => Response) | undefined;
  let lists = 0;
  const writes: WriteRecord[] = [];
  const same = (id: unknown) => typeof id === "string" && id.toLowerCase() === tenantId.toLowerCase();
  const stateOf = (e: Entitlement): string => {
    const at = now().getTime();
    if (at < Date.parse(e.effectiveFrom)) return "future";
    if (e.effectiveTo !== null && at >= Date.parse(e.effectiveTo)) return "past";
    return "current";
  };
  const view = (e: Entitlement): Entitlement => ({ ...e, state: stateOf(e) });
  const quoted = (e: Entitlement) => `"${e.rowVersion}"`;
  const checkTerms = (key: string, value: string | null | undefined, contractRef: string | null | undefined, reason: string | null | undefined) => {
    const v = (value ?? "").trim();
    const isBool = ["sms.included", "email.included", "allowance.blockEssential", "sms.separateSubaccount", "sms.campaignPerRooftop",
      "sms.allowThirdPartyLeadConsent", "sms.dealerOwnedAccount", "email.dealerOwnedAccount"].includes(key);
    if (isBool ? !/^(true|false)$/i.test(v) : !/^\d+$/.test(v)) return invalid("value", "Must be a whole number, 0 or more.");
    const c = (contractRef ?? "").trim();
    if (c.length === 0 || c.length > 100) return invalid("contractRef", "Required.");
    const r = (reason ?? "").trim();
    if (r.length === 0 || r.length > 500) return invalid("reason", "Required.");
    return undefined;
  };
  const conflictsWith = (key: string, rooftopId: string | null, from: number, to: number | null, except?: string) =>
    rows.some(
      (e) =>
        e.id !== except &&
        e.key === key &&
        (e.rooftopId ?? "") === (rooftopId ?? "") &&
        overlaps(Date.parse(e.effectiveFrom), e.effectiveTo === null ? null : Date.parse(e.effectiveTo), from, to),
    );

  const handlers = [
    http.get("/ops/tenants/:tenantId/entitlements", ({ params }) => {
      if (!same(params["tenantId"])) return undefined;
      lists += 1;
      if (listOverride !== undefined) return listOverride();
      return HttpResponse.json(rows.map(view));
    }),
    http.post("/ops/tenants/:tenantId/entitlements", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = (await request.json()) as GrantRequest;
      writes.push({ kind: "grant", ifMatch: request.headers.get("If-Match"), body });
      if (override !== undefined) return await override();
      if (body.effectiveFrom === undefined || body.effectiveFrom === null) return invalid("effectiveFrom", "Required.");
      const key = body.key ?? "";
      const refused = checkTerms(key, body.value, body.contractRef, body.reason);
      if (refused !== undefined) return refused;
      const from = Date.parse(body.effectiveFrom);
      const to = body.effectiveTo === undefined || body.effectiveTo === null ? null : Date.parse(body.effectiveTo);
      if (conflictsWith(key, body.rooftopId ?? null, from, to)) {
        return problemResponse(409, "entitlement-overlap", "The period overlaps another entitlement for this key at this level.");
      }
      const created = entitlement({
        id: fakeEntitlementId(9000 + writes.length),
        key,
        value: (body.value ?? "").trim().toLowerCase(),
        rooftopId: body.rooftopId ?? null,
        effectiveFrom: new Date(from).toISOString(),
        effectiveTo: to === null ? null : new Date(to).toISOString(),
        contractRef: (body.contractRef ?? "").trim(),
        reason: (body.reason ?? "").trim(),
      });
      rows = [...rows, created];
      return HttpResponse.json(view(created), { status: 201, headers: { ETag: quoted(created) } });
    }),
    http.post("/ops/tenants/:tenantId/entitlements/:entitlementId/replace", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const id = String(params["entitlementId"]);
      const body = (await request.json()) as ReplaceRequest;
      const ifMatch = request.headers.get("If-Match");
      writes.push({ kind: "replace", entitlementId: id, ifMatch, body });
      if (override !== undefined) return await override();
      const old = rows.find((e) => e.id === id);
      if (old === undefined) return problemResponse(404, "not-found", "The tenant or record was not found.");
      if (ifMatch === null) return problemResponse(428, "precondition-required", "Changing an entitlement needs an If-Match header.");
      if (ifMatch !== quoted(old)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      if (body.effectiveFrom === undefined || body.effectiveFrom === null) return invalid("effectiveFrom", "Required.");
      const from = Date.parse(body.effectiveFrom);
      const oldTo = old.effectiveTo === null ? null : Date.parse(old.effectiveTo);
      if (oldTo !== null && oldTo <= now().getTime()) return invalid("entitlementId", "This period has already ended; grant a new one instead.");
      if (from <= Date.parse(old.effectiveFrom)) return invalid("effectiveFrom", "Must be after the start of the period being replaced.");
      if (oldTo !== null && from >= oldTo) return invalid("effectiveFrom", "Must be before the end of the period being replaced.");
      const refused = checkTerms(old.key, body.value, body.contractRef, body.reason);
      if (refused !== undefined) return refused;
      const ended = { ...old, effectiveTo: new Date(from).toISOString(), rowVersion: nextVersion() };
      const created = entitlement({
        id: fakeEntitlementId(9000 + writes.length),
        key: old.key,
        value: (body.value ?? "").trim().toLowerCase(),
        rooftopId: old.rooftopId,
        effectiveFrom: new Date(from).toISOString(),
        effectiveTo: old.effectiveTo,
        contractRef: (body.contractRef ?? "").trim(),
        reason: (body.reason ?? "").trim(),
      });
      rows = [...rows.map((e) => (e.id === id ? ended : e)), created];
      return HttpResponse.json(view(created), { status: 201, headers: { ETag: quoted(created) } });
    }),
    http.post("/ops/tenants/:tenantId/entitlements/:entitlementId/end", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const id = String(params["entitlementId"]);
      const body = (await request.json()) as EndRequest;
      const ifMatch = request.headers.get("If-Match");
      writes.push({ kind: "end", entitlementId: id, ifMatch, body });
      if (override !== undefined) return await override();
      if (body.endAt === undefined || body.endAt === null) return invalid("endAt", "Required.");
      if ((body.reason ?? "").trim() === "") return invalid("reason", "Required to end an entitlement.");
      const old = rows.find((e) => e.id === id);
      if (old === undefined) return problemResponse(404, "not-found", "The tenant or record was not found.");
      if (ifMatch === null) return problemResponse(428, "precondition-required", "Changing an entitlement needs an If-Match header.");
      if (ifMatch !== quoted(old)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      const end = Date.parse(body.endAt);
      if (end < Date.parse(old.effectiveFrom)) return invalid("endAt", "Must not be before the entitlement's start (effectiveFrom).");
      if (old.effectiveTo !== null && end > Date.parse(old.effectiveTo)) return invalid("endAt", "Must not be after the current end.");
      const ended = { ...old, effectiveTo: new Date(end).toISOString(), rowVersion: nextVersion() };
      rows = rows.map((e) => (e.id === id ? ended : e));
      return new HttpResponse(null, { status: 204, headers: { ETag: quoted(ended) } });
    }),
    http.post("/ops/tenants/:tenantId/entitlements/:entitlementId/cancel", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const id = String(params["entitlementId"]);
      const body = (await request.json()) as CancelRequest;
      const ifMatch = request.headers.get("If-Match");
      writes.push({ kind: "cancel", entitlementId: id, ifMatch, body });
      if (override !== undefined) return await override();
      if (ifMatch === null) return problemResponse(428, "precondition-required", "Changing an entitlement needs an If-Match header.");
      const scheduled = rows.find((e) => e.id === id);
      if (scheduled === undefined) return problemResponse(404, "not-found", "The tenant or record was not found.");
      if (ifMatch !== quoted(scheduled)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      if ((body.reason ?? "").trim() === "") return invalid("reason", "Required to cancel an entitlement.");
      const start = Date.parse(scheduled.effectiveFrom);
      if (start <= now().getTime()) return invalid("entitlementId", "This change has already started, so it cannot be cancelled.");
      if (scheduled.effectiveTo !== null && Date.parse(scheduled.effectiveTo) <= start) return invalid("entitlementId", "This change was already cancelled.");
      const cancelled = { ...scheduled, effectiveTo: scheduled.effectiveFrom, rowVersion: nextVersion() };
      const earlier = rows.find(
        (e) =>
          e.id !== id &&
          e.key === scheduled.key &&
          (e.rooftopId ?? "") === (scheduled.rooftopId ?? "") &&
          e.effectiveTo !== null &&
          Date.parse(e.effectiveTo) === start &&
          Date.parse(e.effectiveFrom) < start,
      );
      const extended = earlier === undefined ? undefined : { ...earlier, effectiveTo: scheduled.effectiveTo, rowVersion: nextVersion() };
      rows = rows.map((e) => (e.id === id ? cancelled : extended !== undefined && e.id === extended.id ? extended : e));
      return HttpResponse.json(
        { cancelled: view(cancelled), extended: extended === undefined ? null : view(extended) },
        { headers: { ETag: quoted(cancelled) } },
      );
    }),
    http.get("/ops/tenants/:tenantId/usage", ({ params }) => (same(params["tenantId"]) ? HttpResponse.json(usageRows) : undefined)),
    http.get("/ops/tenants/:tenantId/connections", ({ params }) =>
      !same(params["tenantId"])
        ? undefined
        : options.connections === "error"
          ? problemResponse(500, "server-error", "Server error")
          : HttpResponse.json(options.connections ?? []),
    ),
    http.get("/ops/tenants/:tenantId/third-party-consent-sources", ({ params }) =>
      same(params["tenantId"]) ? HttpResponse.json(options.consentSources ?? []) : undefined,
    ),
  ];

  return {
    handlers,
    writes,
    entitlements: () => rows.map(view),
    listRequests: () => lists,
    add: (period) => {
      rows = [...rows, period];
    },
    touch: (id, change = {}) => {
      rows = rows.map((e) => (e.id === id ? { ...e, ...change, rowVersion: nextVersion() } : e));
    },
    setUsage: (next) => {
      usageRows = next;
    },
    answerListWith: (respond) => {
      listOverride = respond;
    },
    answerWritesWith: (respond) => {
      override = respond;
    },
  };
}
