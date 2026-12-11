import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import type { SessionEndReason } from "../../features/admin/area/sessionEnd";
import { settingCatalog } from "../../features/settings/settingCatalog";
import { problemResponse, testAntiforgeryToken } from "../handlers";
import { adminOnboarding, type OnboardingRowFixture } from "./adminOnboarding";
import type { SettingRowFixture, SettingView } from "./settings";
import { fakeRooftopId, fakeServerNow } from "./tenants";

export type AdminOverview = components["schemas"]["AdminOverviewView"];
export type AdminChannel = components["schemas"]["AdminChannelView"];
export type AdminRooftop = components["schemas"]["AdminRooftopView"];
export type AdminOnboarding = components["schemas"]["AdminOnboardingView"];
export { adminOnboarding, type OnboardingRowFixture } from "./adminOnboarding";
export type AdminEntitlement = components["schemas"]["AdminEntitlementView"];
export type AdminUsage = components["schemas"]["AdminUsageView"];
export type AdminLeadSource = components["schemas"]["AdminLeadSourceView"];
export type AdminConnection = components["schemas"]["AdminConnectionView"];
export type AdminHistory = components["schemas"]["AdminHistoryView"];
export type TenantStatus = AdminOverview["status"];

/**
 * Who the fake's requests come from (the sign-in cookie it cannot see):
 * - `dealerAdmin`: a dealership user holding `tenant.admin` (and `crm.configure`) at every store;
 * - `dealerUser`: a dealership user with `crm.configure` but not `tenant.admin` (a general or sales manager);
 * - `operator`: a DealerDynamo staff member (with or without the impersonation headers);
 * - `signedOut`: nobody.
 */
export type FakeAdminCaller = "dealerAdmin" | "dealerUser" | "operator" | "signedOut";

/** One stored impersonation session of the fake's dealer. */
export interface SessionFixture {
  sessionId: string;
  startedAt: string;
  expiresAt: string;
  endedAt?: string | null;
  /** Started by the calling staff member (default true). */
  mine?: boolean;
  /** Default "Walk the dealer through the keys screen". A blank reason makes the session invalid, as on the server. */
  reason?: string;
}

/** One request the fake received, with the impersonation headers it carried. Never a body or another header. */
export interface AdminRequest {
  method: string;
  /** The path, without the query string. */
  path: string;
  query: string;
  tenantHeader: string | null;
  sessionHeader: string | null;
  /** Either impersonation header was present. */
  impersonated: boolean;
}

export interface FakeAdminOptions {
  /** The fake's one dealer. Requests naming another dealer are answered as for an unknown dealer. */
  tenantId: string;
  caller?: FakeAdminCaller;
  status?: TenantStatus;
  name?: string;
  /** The dealer's stores, in name order (the server's). Default one store. */
  rooftops?: AdminRooftop[];
  trialEndsAt?: string | null;
  channels?: AdminChannel[];
  /** The onboarding answer as given (for shapes the server's builder never makes, such as an unknown step). Wins over `onboardingRows`. */
  onboarding?: AdminOnboarding;
  /** The stored onboarding rows; the fake builds the answer from them and `rooftops` as the server does (`adminOnboarding`). */
  onboardingRows?: OnboardingRowFixture[];
  entitlements?: AdminEntitlement[];
  /**
   * Usage per unit as given (`group` for the dealer-level entry, else the store's id). A unit not given gets the server's shape: Sms and
   * Email, no units, the terms from `entitlements` and `channels`.
   */
  usage?: Partial<Record<string, AdminUsage[]>>;
  leadSources?: AdminLeadSource[];
  connections?: AdminConnection[];
  /** History newest first, as the server orders it; the fake applies `take`. */
  history?: AdminHistory[];
  settings?: SettingRowFixture[];
  sessions?: SessionFixture[];
  /**
   * Whether a dealership caller's roles cover every store (default true). False: `tenant.admin` and `crm.configure` at the first
   * store only, so `/api/admin` is refused (403, "every rooftop"), another store is 404 and a group-wide setting is 403.
   */
  everyStore?: boolean;
  /** The server's clock. Default `fakeServerNow`. */
  now?: () => Date;
}

/** A held request: `arrived` resolves when the fake has received it; it is answered after `release()`. */
export interface HeldRequest {
  arrived: Promise<void>;
  release: () => void;
}

export interface FakeAdminServer {
  handlers: HttpHandler[];
  /** Every request received, in order. */
  requests: AdminRequest[];
  /** The requests that carried either impersonation header. */
  impersonatedRequests: () => AdminRequest[];
  sessions: () => readonly Readonly<Required<SessionFixture>>[];
  settingRows: () => readonly SettingRowFixture[];
  connections: () => readonly AdminConnection[];
  /** Ends a session as another staff member would (the next request with it is refused `impersonation-ended`). */
  endSession: (sessionId: string) => void;
  setStatus: (status: TenantStatus) => void;
  /** The provider refuses the next key entry with this code (400 `errors.credentials`, with the connection's new ETag). */
  refuseNextKeys: (code: string) => void;
  /** The next key entry is for another provider account (409 `account-changed`, with the new ETag). */
  nextKeysFromAnotherAccount: () => void;
  /** Holds the next request to `method path` until released. */
  hold: (method: string, path: string) => HeldRequest;
  /** Changes who the requests come from (an administrator whose right is removed mid-visit becomes `dealerUser`). */
  setCaller: (caller: FakeAdminCaller) => void;
}

const defaultReason = "Walk the dealer through the keys screen";
const sessionLifetimeMs = 30 * 60_000;
const sessionMaximumMs = 8 * 60 * 60_000;
const maxHistoryTake = 200;
const defaultHistoryTake = 50;
const guid = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const emptyGuid = "00000000-0000-0000-0000-000000000000";

let sequence = 0;
function nextVersion(): string {
  sequence += 1;
  return btoa(`a${String(sequence).padStart(7, "0")}`);
}
const quoted = (rowVersion: string) => `"${rowVersion}"`;

/** Records the session end reasons the area reported, in order. */
export interface SessionLossRecorder {
  reasons: SessionEndReason[];
  onSessionLost: (reason: SessionEndReason) => void;
}

export function recordSessionLosses(): SessionLossRecorder {
  const reasons: SessionEndReason[] = [];
  return { reasons, onSessionLost: (reason) => reasons.push(reason) };
}

/** A made-up session id. */
export function fakeSessionId(n: number): string {
  return `00000000-0000-4000-8000-0000000e${String(n).padStart(4, "0")}`;
}

/** A live session of the calling staff member, started 10 minutes before `now`, expiring 20 minutes after it. */
export function liveSession(n: number, now: Date = fakeServerNow, overrides: Partial<SessionFixture> = {}): SessionFixture {
  return {
    sessionId: fakeSessionId(n),
    startedAt: new Date(now.getTime() - 10 * 60_000).toISOString(),
    expiresAt: new Date(now.getTime() + 20 * 60_000).toISOString(),
    ...overrides,
  };
}

/** A made-up dealer-owned connection (Twilio texting unless overridden), keys saved. */
export function adminConnection(n: number, overrides: Partial<AdminConnection> = {}): AdminConnection {
  return {
    id: `00000000-0000-4000-8000-0000000cc${String(n).padStart(3, "0")}`,
    channel: "Sms",
    provider: "Twilio",
    rooftopId: null,
    ownership: "Dealer",
    status: "Active",
    secretHint: "1234",
    secretSetAt: "2026-12-01T12:00:00Z",
    secretSetBy: "Dana Example",
    lastVerifiedAt: "2026-12-01T12:00:00Z",
    lastErrorCode: null,
    rowVersion: nextVersion(),
    providerHandlesStopReply: null,
    ...overrides,
  };
}

const forbidden = (title: string, extensions: Record<string, unknown> = {}) => problemResponse(403, "forbidden", title, extensions);
const invalid = (field: string, message: string) =>
  problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors: { [field]: message } });
const notFound = (title: string) => problemResponse(404, "not-found", title);
const stale = () => problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
const preconditionRequired = () => problemResponse(428, "precondition-required", "This update needs an If-Match header.");
const tenantAccessDenied = () => problemResponse(403, "tenant-access-denied", "Access to the dealership is not available for this account.");
const rooftopNotFound = () => notFound("The rooftop was not found.");

/** The If-Match header as the server reads it: absent (or blank), one strong quoted value, or malformed. */
function readIfMatch(request: Request): { kind: "absent" } | { kind: "malformed" } | { kind: "value"; value: string } {
  const raw = request.headers.get("If-Match");
  if (raw === null || raw.trim() === "") return { kind: "absent" };
  const value = raw.trim();
  return /^"[^",]+"$/.test(value) ? { kind: "value", value } : { kind: "malformed" };
}

type Area = "admin" | "settings" | "ops";

/** What the pipeline worked out for a request that got through it. */
interface Passed {
  /** Under a valid impersonation session (staff viewing as the dealer). */
  session: boolean;
}

/**
 * For a test about a dealer the server does not know: what the server answers when the impersonation header (or the session route)
 * names an unknown dealer. Add them before (`server.use(...unknownDealerHandlers(), ...fake.handlers)`) so a fake's own dealer wins.
 * The start of a session checks the reason before the dealer, as the server does.
 */
export function unknownDealerHandlers(): HttpHandler[] {
  const header = (request: Request) =>
    request.headers.get("X-Impersonate-Tenant") === null ? undefined : forbidden("Impersonation sessions cannot be changed or read while impersonating.");
  const unknownTenant = ({ request }: { request: Request }) => header(request) ?? notFound("The tenant was not found.");
  const antiforgery = (request: Request) =>
    request.headers.get("X-CSRF-TOKEN") === testAntiforgeryToken
      ? undefined
      : problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
  // Renew and end are writes: antiforgery first, then the operator group's header refusal, as on the server.
  const unknownSession = ({ request }: { request: Request }) =>
    antiforgery(request) ?? header(request) ?? notFound("The tenant or session was not found.");
  return [
    http.all(/\/api\/(admin|settings)(\/|$|\?)/, ({ request }) =>
      request.headers.get("X-Impersonate-Tenant") === null ? undefined : notFound("The tenant was not found."),
    ),
    http.get("/ops/tenants/:tenantId/impersonation", unknownTenant),
    http.post("/ops/tenants/:tenantId/impersonation", async ({ request }) => {
      const refused = antiforgery(request) ?? header(request);
      if (refused !== undefined) return refused;
      const body = (await request.json()) as { reason?: string | null };
      const reason = (body.reason ?? "").trim();
      return reason === "" || reason.length > 500 ? invalid("reason", "Required, 1 to 500 characters.") : notFound("The tenant was not found.");
    }),
    http.post("/ops/tenants/:tenantId/impersonation/:sessionId/renew", unknownSession),
    http.delete("/ops/tenants/:tenantId/impersonation/:sessionId", unknownSession),
  ];
}

/**
 * MSW handlers for the dealer administration API (`/api/admin`), the dealer settings API (`/api/settings`) and the impersonation
 * sessions (`/ops/tenants/{id}/impersonation`), with the real server's status codes, reason codes and order of checks (see Task 2
 * report, Phase 1, section 6): the tenant resolution middleware first (impersonation headers, sign-in, dealer status, sessions),
 * then antiforgery on writes, then the permission filters, then each handler's own checks. It is never more permissive than the
 * server, and records which requests carried the impersonation headers.
 */
/** Ordinal string order (the server's `StringComparer.Ordinal` for ASCII keys). */
const ordinal = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

export function fakeAdminServer(options: FakeAdminOptions): FakeAdminServer {
  const { tenantId } = options;
  let caller: FakeAdminCaller = options.caller ?? "dealerAdmin";
  const now = options.now ?? (() => fakeServerNow);
  let status: TenantStatus = options.status ?? "Active";
  const rooftops: AdminRooftop[] = options.rooftops ?? [{ rooftopId: fakeRooftopId(1), name: "Example Motors North" }];
  let settingRows: SettingRowFixture[] = [...(options.settings ?? [])];
  let connections: AdminConnection[] = [...(options.connections ?? [])];
  let sessions: Required<SessionFixture>[] = (options.sessions ?? []).map((s) => ({ endedAt: null, mine: true, reason: defaultReason, ...s }));
  const requests: AdminRequest[] = [];
  const holds = new Map<string, { arrive: () => void; released: Promise<void> }>();
  let keyRefusal: string | undefined;
  let anotherAccount = false;

  const same = (id: string | null | undefined) => id !== null && id !== undefined && id.toLowerCase() === tenantId.toLowerCase();
  const isRooftop = (id: string) => rooftops.some((r) => r.rooftopId.toLowerCase() === id.toLowerCase());
  const everyStore = options.everyStore ?? true;
  /** A store the caller's `crm.configure` covers (staff in a session: every store). */
  const inScope = (id: string) =>
    isRooftop(id) && (caller === "operator" || everyStore || id.toLowerCase() === (rooftops[0]?.rooftopId ?? "").toLowerCase());
  const nowMs = () => now().getTime();

  /** An entitlement's value at a unit now, as the server resolves it: the store's period, then the group's, then the default. */
  const entitlementAt = (key: string, rooftopId: string | null, fallback: string) => {
    const covering = (level: string | null) =>
      (options.entitlements ?? []).find(
        (e) =>
          e.key === key &&
          (e.rooftopId ?? "").toLowerCase() === (level ?? "").toLowerCase() &&
          Date.parse(e.effectiveFrom) <= nowMs() &&
          (e.effectiveTo === null || Date.parse(e.effectiveTo) > nowMs()),
      )?.value;
    return (rooftopId === null ? undefined : covering(rooftopId)) ?? covering(null) ?? fallback;
  };
  /**
   * A unit's usage as the server shapes it (`AdminEndpoints.UsageViewsAsync`): always Sms then Email, the month of now (the UTC month:
   * the server's rule when no zone is set; the fake models no zones), no units, no marks. Terms from the fake's entitlements: not included
   * or an allowance of 0 is unlimited (`AllowanceTerms.Unlimited`); a dealer-owned channel (the overview's mode, else the contract) never
   * blocks. `usage` given for a unit wins, as given.
   */
  const usageOf = (rooftopId: string | null): AdminUsage[] => {
    const given = options.usage?.[rooftopId ?? "group"];
    if (given !== undefined) return given;
    const at = now();
    const periodStart = `${String(at.getUTCFullYear())}-${String(at.getUTCMonth() + 1).padStart(2, "0")}-01`;
    return (["Sms", "Email"] as const).map((channel) => {
      const prefix = channel === "Sms" ? "sms" : "email";
      const included = entitlementAt(`${prefix}.included`, rooftopId, "false") === "true";
      const stored = entitlementAt(`${prefix}.monthlyAllowance`, rooftopId, "0");
      // `int.Parse(..., NumberStyles.None)`: digits only, at most int.MaxValue. Anything else cannot be read (even for a channel outside
      // the contract, since the server parses before it looks at "included"): no allowance, not unlimited, never blocks.
      if (!/^\d+$/.test(stored) || Number(stored) > 2_147_483_647) {
        return { channel, periodStart, units: 0, allowance: null, unlimited: false, blocksAtAllowance: false, crossed80At: null, crossed100At: null };
      }
      const units = Number(stored);
      const unlimited = !included || units === 0;
      const mode = options.channels?.find((c) => c.channel === channel)?.accountMode;
      const dealerOwned = mode === undefined ? entitlementAt(`${prefix}.dealerOwnedAccount`, null, "false") === "true" : mode === "DealerOwned";
      return {
        channel,
        periodStart,
        units: 0,
        allowance: unlimited ? null : units,
        unlimited,
        blocksAtAllowance: !dealerOwned && !unlimited,
        crossed80At: null,
        crossed100At: null,
      };
    });
  };

  function record(request: Request): void {
    const url = new URL(request.url);
    const tenantHeader = request.headers.get("X-Impersonate-Tenant");
    const sessionHeader = request.headers.get("X-Impersonation-Session");
    requests.push({
      method: request.method,
      path: url.pathname,
      query: url.search,
      tenantHeader,
      sessionHeader,
      impersonated: tenantHeader !== null || sessionHeader !== null,
    });
  }

  async function heldIfAsked(request: Request): Promise<void> {
    const key = `${request.method} ${new URL(request.url).pathname}`;
    const hold = holds.get(key);
    if (hold === undefined) return;
    holds.delete(key);
    hold.arrive();
    await hold.released;
  }

  /** `ImpersonationSessions.ValidateAsync`: the refusal code, or undefined for the caller's own live session. */
  function sessionRefusal(header: string): string | undefined {
    if (!guid.test(header) || header === emptyGuid) return "impersonation-invalid";
    const row = sessions.find((s) => s.sessionId.toLowerCase() === header.toLowerCase());
    if (row === undefined || !row.mine || Date.parse(row.startedAt) > nowMs() || row.reason.trim() === "") return "impersonation-invalid";
    if (status === "Closed") return "tenant-closed";
    if (row.endedAt !== null) return "impersonation-ended";
    if (Date.parse(row.expiresAt) <= nowMs()) return "impersonation-expired";
    return undefined;
  }

  /**
   * The request pipeline up to the handler. `marked`: the endpoint allows impersonated writes (only `PUT /api/settings/{key}`).
   * Returns the refusal, or what the handler needs to know.
   */
  async function pipeline(request: Request, area: Area, marked = false, pathTenant?: string): Promise<Response | Passed | undefined> {
    // Another dealer's request from staff is not this fake's: it falls through to the next handler (another fake, or
    // `unknownDealerHandlers`). A dealership user's is answered here: the server refuses them before looking at any dealer.
    if (caller === "operator") {
      const named = request.headers.get("X-Impersonate-Tenant")?.trim();
      if (named !== undefined && guid.test(named) && named !== emptyGuid && !same(named)) return undefined;
      if (pathTenant !== undefined && !same(pathTenant)) return undefined;
    }
    record(request);
    await heldIfAsked(request);
    const tenantHeader = request.headers.get("X-Impersonate-Tenant");
    const sessionHeader = request.headers.get("X-Impersonation-Session");
    const write = !["GET", "HEAD"].includes(request.method);

    // TenantResolutionMiddleware, in its order.
    if (tenantHeader === null && sessionHeader !== null) {
      return forbidden("X-Impersonation-Session is only valid with X-Impersonate-Tenant.");
    }
    if (tenantHeader !== null && caller !== "operator") {
      return forbidden("Impersonation is only available to platform operators.");
    }
    if (caller === "signedOut") {
      return problemResponse(401, "unauthenticated", "Sign-in required.");
    }
    if (caller !== "operator") {
      // The dealer's status is checked for every request of a dealership user, before the operator policy of /ops.
      if (status !== "Active" && status !== "Trial") return tenantAccessDenied();
      if (area === "ops") return forbidden("You do not have permission to do this.");
    } else if (area === "ops") {
      // The header is ignored by the middleware on /ops. Antiforgery runs before the operator group's filter refuses the header.
      if (write && request.headers.get("X-CSRF-TOKEN") !== testAntiforgeryToken) {
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }
      if (tenantHeader !== null) return forbidden("Impersonation sessions cannot be changed or read while impersonating.");
      return { session: false };
    } else {
      if (tenantHeader === null) return tenantAccessDenied();
      const value = tenantHeader.trim();
      if (value.includes(",") || !guid.test(value) || value === emptyGuid) {
        return invalid("X-Impersonate-Tenant", "X-Impersonate-Tenant must be one tenant id.");
      }
      if (write) {
        if (status === "Closed") return forbidden("A closed dealership can only be viewed.", { reasonCode: "tenant-closed" });
        if (!marked) return forbidden("Impersonation is read-only.");
        if (sessionHeader === null) {
          return forbidden("Impersonation is read-only.", { detail: "Start an impersonation session and send its id in X-Impersonation-Session." });
        }
      }
      if (sessionHeader !== null) {
        const refusal = sessionRefusal(sessionHeader);
        if (refusal !== undefined) {
          return forbidden("The impersonation session is not valid.", {
            detail: "It may have expired or ended, or belong to another operator or dealership. Start or renew a session.",
            reasonCode: refusal,
          });
        }
      }
    }

    // Antiforgery, on every write.
    if (write && request.headers.get("X-CSRF-TOKEN") !== testAntiforgeryToken) {
      return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
    }

    // The permission filters.
    const session = caller === "operator" && sessionHeader !== null;
    if (area === "admin" && !((caller === "dealerAdmin" && everyStore) || session)) {
      return forbidden("You do not have permission to do this.", { detail: "This needs the permission at every rooftop of the dealership." });
    }
    if (area === "settings" && caller === "operator" && !session) {
      return forbidden("You do not have permission to do this.");
    }
    return { session };
  }

  const find = (key: string, rooftopId: string | null) =>
    settingRows.find((r) => r.key === key && (r.rooftopId ?? "").toLowerCase() === (rooftopId ?? "").toLowerCase());

  const views = (rooftopId: string | null): SettingView[] =>
    settingCatalog.map((d) => {
      const own = d.scope !== "Tenant" && rooftopId !== null ? find(d.key, rooftopId) : undefined;
      const group = d.scope !== "Rooftop" ? find(d.key, null) : undefined;
      const fits = rooftopId === null ? d.scope !== "Rooftop" : d.scope !== "Tenant";
      const level = d.scope === "Tenant" ? null : rooftopId;
      return {
        key: d.key,
        value: own?.value ?? group?.value ?? d.defaultValue,
        source: own !== undefined ? "rooftop" : group !== undefined ? "tenant" : "default",
        editable: d.tier === "Dealer" && fits,
        type: d.serverType,
        scope: d.scope,
        editableBy: d.tier,
        enumValues: d.control.type === "choice" ? d.control.options.map((o) => o.value) : null,
        rowVersion: find(d.key, level)?.rowVersion ?? null,
      };
    });

  /** The value check of the catalog (the server's validators are richer; the fake refuses at least what these refuse). */
  function valueProblem(key: string, value: string): string | undefined {
    const definition = settingCatalog.find((d) => d.key === key);
    if (definition === undefined) return "Unknown setting.";
    const trimmed = value.trim();
    if (trimmed === "") return "A value is required.";
    const control = definition.control;
    if (control.type === "number") {
      const n = Number(trimmed);
      if (!Number.isInteger(n)) return "Must be a whole number.";
      if (n < control.min || n > control.max) return `Must be between ${String(control.min)} and ${String(control.max)}.`;
    }
    if (control.type === "yesNo" && trimmed !== "true" && trimmed !== "false") return "Must be true or false.";
    if (control.type === "time" && (!/^\d{2}:\d{2}$/.test(trimmed) || trimmed < control.earliest || trimmed > control.latest)) {
      return `Must be a time from ${control.earliest} to ${control.latest}.`;
    }
    if (control.type === "text" && trimmed.length > control.maxLength) return `At most ${String(control.maxLength)} characters.`;
    return undefined;
  }

  /** A GUID query value: absent, valid, or malformed (the framework's binding refuses it with 400 before the filters). */
  function guidQuery(request: Request, name: string): { kind: "absent" } | { kind: "malformed" } | { kind: "value"; value: string } {
    const raw = new URL(request.url).searchParams.get(name);
    if (raw === null || raw === "") return { kind: "absent" };
    return guid.test(raw) ? { kind: "value", value: raw } : { kind: "malformed" };
  }
  const badQuery = (name: string) => invalid(name, `The value is not valid for ${name}.`);

  const read = (path: string, answer: (request: Request) => Response | Promise<Response>, area: Area = "admin") =>
    http.get(path, async ({ request }) => {
      const passed = await pipeline(request, area);
      if (passed === undefined) return undefined;
      return passed instanceof Response ? passed : answer(request);
    });

  const handlers: HttpHandler[] = [
    read("/api/admin/overview", () =>
      HttpResponse.json({
        name: options.name ?? "Example Motors Group",
        status,
        trialEndsAt: options.trialEndsAt ?? null,
        channels: options.channels ?? [],
        rooftops,
      } satisfies AdminOverview),
    ),
    read("/api/admin/onboarding", () => HttpResponse.json(options.onboarding ?? adminOnboarding(rooftops, options.onboardingRows))),
    // As the server: periods that ended at or before now are left out (a cancelled scheduled change, ended at its own future start,
    // still comes back), ordered by key (ordinal), start, the group's period first, then the store.
    read("/api/admin/entitlements", () =>
      HttpResponse.json(
        (options.entitlements ?? [])
          .filter((e) => e.effectiveTo === null || Date.parse(e.effectiveTo) > nowMs())
          .sort(
            (x, y) =>
              ordinal(x.key, y.key) ||
              Date.parse(x.effectiveFrom) - Date.parse(y.effectiveFrom) ||
              Number(x.rooftopId !== null) - Number(y.rooftopId !== null) ||
              ordinal((x.rooftopId ?? "").toLowerCase(), (y.rooftopId ?? "").toLowerCase()),
          ),
      ),
    ),
    read("/api/admin/usage", (request) => {
      const rooftop = guidQuery(request, "rooftopId");
      if (rooftop.kind === "malformed") return badQuery("rooftopId");
      if (rooftop.kind === "absent") return HttpResponse.json(usageOf(null));
      if (!isRooftop(rooftop.value)) return rooftopNotFound();
      return HttpResponse.json(usageOf(rooftop.value));
    }),
    read("/api/admin/usage/stores", () =>
      HttpResponse.json([
        { rooftopId: null, usage: usageOf(null) },
        // As the server: the stores by name, then id.
        ...[...rooftops]
          .sort((a, b) => ordinal(a.name, b.name) || ordinal(a.rooftopId.toLowerCase(), b.rooftopId.toLowerCase()))
          .map((r) => ({ rooftopId: r.rooftopId, usage: usageOf(r.rooftopId) })),
      ]),
    ),
    // As the server: by the day of approval, then the approval's id (the fake has none: the lead source's id stands in).
    read("/api/admin/lead-sources", () =>
      HttpResponse.json(
        [...(options.leadSources ?? [])].sort(
          (x, y) => Date.parse(x.approvedAt) - Date.parse(y.approvedAt) || ordinal(x.leadSourceId.toLowerCase(), y.leadSourceId.toLowerCase()),
        ),
      ),
    ),
    read("/api/admin/connections", () => HttpResponse.json(connections)),
    read("/api/admin/history", (request) => {
      const raw = new URL(request.url).searchParams.get("take");
      let take = defaultHistoryTake;
      if (raw !== null && raw !== "") {
        if (!/^-?\d+$/.test(raw)) return badQuery("take");
        take = Number(raw);
        if (take < 1) return invalid("take", `From 1 to ${String(maxHistoryTake)}.`);
      }
      return HttpResponse.json((options.history ?? []).slice(0, Math.min(take, maxHistoryTake)));
    }),

    http.put("/api/admin/connections/:connectionId/secret", async ({ request, params }) => {
      const passed = await pipeline(request, "admin");
      if (passed === undefined || passed instanceof Response) return passed;
      // The handler's own refusal of impersonation is unreachable: the middleware refused it first (not marked).
      const body = (await request.json()) as { credentials?: Record<string, unknown> | null };
      const credentials = body.credentials;
      if (credentials === undefined || credentials === null) return invalid("credentials", "Required.");
      const ifMatch = readIfMatch(request);
      if (ifMatch.kind === "absent") return preconditionRequired();
      if (ifMatch.kind === "malformed") return stale();
      const target = connections.find((c) => c.id.toLowerCase() === String(params["connectionId"]).toLowerCase());
      if (target === undefined || target.ownership !== "Dealer") return notFound("The connection was not found.");
      const fields = target.provider === "Twilio" ? ["twilioAuthToken", "twilioApiKeySid", "twilioApiKeySecret"] : ["sendGridApiKey"];
      const foreign = Object.keys(credentials).find((name) => credentials[name] !== undefined && credentials[name] !== null && !fields.includes(name));
      if (foreign !== undefined) return invalid(`credentials.${foreign}`, "Not a field of this provider.");
      const required = target.provider === "Twilio" ? "twilioAuthToken" : "sendGridApiKey";
      const secret = credentials[required];
      if (typeof secret !== "string" || secret.trim() === "" || /[\s\p{Cc}]/u.test(secret)) return invalid(`credentials.${required}`, "Required.");
      if (target.rowVersion === null || ifMatch.value !== quoted(target.rowVersion)) return stale();
      const replace = (changes: Partial<AdminConnection>): AdminConnection => {
        const changed = { ...target, ...changes, rowVersion: nextVersion() };
        connections = connections.map((c) => (c === target ? changed : c));
        return changed;
      };
      if (keyRefusal !== undefined) {
        const code = keyRefusal;
        keyRefusal = undefined;
        const changed = replace({ lastErrorCode: code });
        return problemResponse(
          400,
          "validation-failed",
          "The request is not valid.",
          { detail: "One or more fields are invalid.", errors: { credentials: code } },
          { ETag: quoted(changed.rowVersion ?? "") },
        );
      }
      if (anotherAccount) {
        anotherAccount = false;
        const changed = replace({});
        return problemResponse(409, "conflict", "These keys are for a different account.", { reasonCode: "account-changed" }, {
          ETag: quoted(changed.rowVersion ?? ""),
        });
      }
      const at = now().toISOString();
      const changed = replace({
        secretHint: secret.slice(-4),
        secretSetAt: at,
        secretSetBy: "Dana Example",
        lastVerifiedAt: at,
        lastErrorCode: null,
        status: target.status === "AuthFailed" ? "Active" : target.status,
      });
      return new HttpResponse(null, { status: 204, headers: { ETag: quoted(changed.rowVersion ?? "") } });
    }),

    http.get("/api/settings", async ({ request }) => {
      const passed = await pipeline(request, "settings");
      if (passed === undefined || passed instanceof Response) return passed;
      const rooftop = guidQuery(request, "rooftopId");
      if (rooftop.kind === "malformed") return badQuery("rooftopId");
      if (rooftop.kind === "value" && !inScope(rooftop.value)) return rooftopNotFound();
      return HttpResponse.json(views(rooftop.kind === "value" ? rooftop.value : null));
    }),

    http.put("/api/settings/:key", async ({ request, params }) => {
      const passed = await pipeline(request, "settings", true);
      if (passed === undefined || passed instanceof Response) return passed;
      const key = String(params["key"]);
      const body = (await request.json()) as { rooftopId?: string | null; value?: string | null };
      const definition = settingCatalog.find((d) => d.key === key);
      if (definition === undefined) return invalid("key", "Unknown setting.");
      if (body.value === undefined || body.value === null) return invalid("value", "Required.");
      const rooftopId = body.rooftopId ?? null;
      if (rooftopId !== null && !inScope(rooftopId)) return rooftopNotFound();
      if (rooftopId === null && !(caller === "operator" || everyStore)) return forbidden("Tenant-wide settings need crm.configure at every rooftop.");
      const ifMatch = readIfMatch(request);
      if (ifMatch.kind === "malformed") return stale();
      // Under a session the operator acts with the Dealer tier, as the dealer does.
      if (definition.tier !== "Dealer") return forbidden("This setting cannot be changed at your level.");
      if ((rooftopId === null && definition.scope === "Rooftop") || (rooftopId !== null && definition.scope === "Tenant")) {
        return invalid("rooftopId", "This setting is not set at this level: send a rooftopId for a rooftop setting, none for a tenant setting.");
      }
      const problem = valueProblem(key, body.value);
      if (problem !== undefined) return invalid("value", problem);
      const target = find(key, rooftopId);
      if (target === undefined && ifMatch.kind === "value") return stale();
      if (target !== undefined && ifMatch.kind === "absent") return preconditionRequired();
      if (target !== undefined && ifMatch.kind === "value" && ifMatch.value !== quoted(target.rowVersion)) return stale();
      const saved: SettingRowFixture = { key, rooftopId, value: body.value.trim(), rowVersion: nextVersion() };
      settingRows = target === undefined ? [...settingRows, saved] : settingRows.map((r) => (r === target ? saved : r));
      return new HttpResponse(null, { status: 204, headers: { ETag: quoted(saved.rowVersion) } });
    }),

    http.delete("/api/settings/:key", async ({ request, params }) => {
      const passed = await pipeline(request, "settings");
      if (passed === undefined || passed instanceof Response) return passed;
      // The handler's own refusal of impersonation is unreachable: the middleware refused it first (not marked).
      const key = String(params["key"]);
      const definition = settingCatalog.find((d) => d.key === key);
      if (definition === undefined) return invalid("key", "Unknown setting.");
      const rooftop = guidQuery(request, "rooftopId");
      if (rooftop.kind === "malformed") return badQuery("rooftopId");
      if (rooftop.kind === "absent" || rooftop.value === emptyGuid) return invalid("rooftopId", "Required: only a store's own value can be cleared.");
      if (!inScope(rooftop.value)) return rooftopNotFound();
      const ifMatch = readIfMatch(request);
      if (ifMatch.kind === "malformed") return stale();
      // 428 comes before the tier, scope and row checks (the handler asks for If-Match before the service runs).
      if (ifMatch.kind === "absent") return preconditionRequired();
      if (definition.tier !== "Dealer") return forbidden("This setting cannot be changed at your level.");
      if (definition.scope === "Tenant") return invalid("rooftopId", "This setting is set for the whole group only, so a store has no value of its own to clear.");
      const target = find(key, rooftop.value);
      if (target === undefined) return notFound("The store has no value of its own for this setting.");
      if (ifMatch.value !== quoted(target.rowVersion)) return stale();
      settingRows = settingRows.filter((r) => r !== target);
      return new HttpResponse(null, { status: 204 });
    }),

    http.get("/ops/tenants/:tenantId/impersonation", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      if (status === "Closed") return HttpResponse.json([]);
      const open = sessions
        .filter((s) => s.endedAt === null && Date.parse(s.startedAt) <= nowMs() && Date.parse(s.expiresAt) > nowMs())
        .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt) || b.sessionId.localeCompare(a.sessionId));
      return HttpResponse.json(open.map((s) => ({ sessionId: s.sessionId, startedAt: s.startedAt, expiresAt: s.expiresAt, mine: s.mine })));
    }),

    http.post("/ops/tenants/:tenantId/impersonation", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      const body = (await request.json()) as { reason?: string | null };
      const reason = (body.reason ?? "").trim();
      // The reason is checked before the dealer is looked up.
      if (reason === "" || reason.length > 500) return invalid("reason", "Required, 1 to 500 characters.");
      if (status === "Closed") {
        return problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed dealership can only be viewed, never changed." });
      }
      const started = now();
      const session: Required<SessionFixture> = {
        sessionId: fakeSessionId(100 + sessions.length),
        startedAt: started.toISOString(),
        expiresAt: new Date(started.getTime() + sessionLifetimeMs).toISOString(),
        endedAt: null,
        mine: true,
        reason,
      };
      sessions = [...sessions, session];
      return HttpResponse.json(
        { sessionId: session.sessionId, expiresAt: session.expiresAt },
        { status: 201, headers: { Location: `/ops/tenants/${tenantId}/impersonation/${session.sessionId}` } },
      );
    }),

    http.post("/ops/tenants/:tenantId/impersonation/:sessionId/renew", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      const session = sessions.find((s) => s.sessionId.toLowerCase() === String(params["sessionId"]).toLowerCase());
      if (session === undefined) return notFound("The tenant or session was not found.");
      if (!session.mine) return forbidden("Only the operator who started the session can renew it.");
      const max = Date.parse(session.startedAt) + sessionMaximumMs;
      if (session.endedAt !== null || Date.parse(session.expiresAt) <= nowMs() || nowMs() >= max) {
        return problemResponse(409, "impersonation-expired", "The impersonation session has ended or reached its maximum length.", {
          detail: "Start a new session.",
        });
      }
      if (status === "Closed") {
        return problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed dealership can only be viewed, never changed." });
      }
      const expiresAt = new Date(Math.min(nowMs() + sessionLifetimeMs, max)).toISOString();
      sessions = sessions.map((s) => (s === session ? { ...s, expiresAt } : s));
      return HttpResponse.json({ expiresAt });
    }),

    http.delete("/ops/tenants/:tenantId/impersonation/:sessionId", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      const session = sessions.find((s) => s.sessionId.toLowerCase() === String(params["sessionId"]).toLowerCase());
      if (session === undefined) return notFound("The tenant or session was not found.");
      if (session.endedAt === null) {
        const endedAt = now().toISOString();
        sessions = sessions.map((s) => (s === session ? { ...s, endedAt } : s));
      }
      return new HttpResponse(null, { status: 204 });
    }),
  ];

  return {
    handlers,
    requests,
    impersonatedRequests: () => requests.filter((r) => r.impersonated),
    sessions: () => sessions,
    settingRows: () => settingRows,
    connections: () => connections,
    endSession: (sessionId) => {
      const endedAt = now().toISOString();
      sessions = sessions.map((s) => (s.sessionId === sessionId && s.endedAt === null ? { ...s, endedAt } : s));
    },
    setStatus: (next) => {
      status = next;
    },
    refuseNextKeys: (code) => {
      keyRefusal = code;
    },
    nextKeysFromAnotherAccount: () => {
      anotherAccount = true;
    },
    hold: (method, path) => {
      let arrive: () => void = () => undefined;
      let release: () => void = () => undefined;
      const arrived = new Promise<void>((resolve) => {
        arrive = resolve;
      });
      const released = new Promise<void>((resolve) => {
        release = resolve;
      });
      holds.set(`${method} ${path}`, { arrive, released });
      return { arrived, release };
    },
    setCaller: (next) => {
      caller = next;
    },
  };
}
