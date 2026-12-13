import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import type { SessionEndReason } from "../../features/admin/area/sessionEnd";
import { settingCatalog } from "../../features/settings/settingCatalog";
import { problemResponse, testAntiforgeryToken } from "../handlers";
import { adminOnboarding, type OnboardingRowFixture } from "./adminOnboarding";
import { fakePeople, type FakePeople } from "./people";
import { peopleWriteHandlers, type PeopleWriteControls } from "./peopleWrites";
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
  /**
   * The stored history. The fake answers it newest first by `at` (the server's order; rows with the same `at` keep the order given) and applies
   * `take`. Its own writes add rows as the server does (`historyRow` builds one).
   */
  history?: AdminHistory[];
  settings?: SettingRowFixture[];
  sessions?: SessionFixture[];
  /**
   * Whether a dealership caller's roles cover every store (default true). False: `tenant.admin` and `crm.configure` at the first
   * store only, so `/api/admin` is refused (403, "every rooftop"), another store is 404 and a group-wide setting is 403.
   */
  everyStore?: boolean;
  /**
   * Where a dealership caller holds `crm.configure` (default true: wherever `everyStore` says). False: nowhere, so every `/api/settings`
   * request is 403 at the filter. "firstStore": the first store only (with `tenant.admin` still everywhere), so another store is 404
   * and a group-wide setting is 403.
   */
  crmConfigure?: boolean | "firstStore";
  /** The server's clock. Default `fakeServerNow`. */
  now?: () => Date;
  /** The calling dealership user's display name: what an accepted key entry records as `secretSetBy`. Default "Dana Example". */
  callerName?: string;
  /** Twilio connections (by id) whose config names no Account SID: a key entry is refused 400 `errors["config.accountSid"]`. */
  twilioWithoutAccountSid?: string[];
  /**
   * The dealership's people (`fakePeople` in ./people), answered by `GET /api/admin/people` and `GET /api/admin/people/options`. Default
   * `fakePeople()`: one Active administrator, "Dana Example", who is the caller when a dealership administrator asks.
   */
  people?: FakePeople;
}

/** A held request: `arrived` resolves when the fake has received it; it is answered after `release()`. */
export interface HeldRequest {
  arrived: Promise<void>;
  release: () => void;
}

export interface FakeAdminServer extends PeopleWriteControls {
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
  /** The session's expiry changes, as when the staff member renews it in another tab. */
  setSessionExpiry: (sessionId: string, expiresAt: string) => void;
  /** Whose session it is: `false` makes it another staff member's (the next request with it is refused `impersonation-invalid`). */
  setSessionMine: (sessionId: string, mine: boolean) => void;
  /** The next start creates the session, then its answer is lost (a network error): the server did it, the browser never heard. */
  loseNextStartResponse: () => void;
  /**
   * The next renew or end meets a change made at the same moment (the server's row version): renew answers 409
   * `impersonation-expired` and end 409 `conflict`, changing nothing.
   */
  raceNext: (route: "renew" | "end") => void;
  setStatus: (status: TenantStatus) => void;
  /** The provider refuses the next key entry with this code (400 `errors.credentials`, with the connection's new ETag). */
  refuseNextKeys: (code: string) => void;
  /**
   * The next key entry is for another provider account. As on the server, this matters only once a key is stored (409 `account-changed`,
   * with the new ETag, recorded as the connection's `lastErrorCode`); a first key entry is accepted.
   */
  nextKeysFromAnotherAccount: () => void;
  /** The next accepted key entry would bring an AuthFailed connection back to Active beside another Active one: 409 without a reason code. */
  nextKeysCollide: () => void;
  /** Holds the next request to `method path` until released. */
  hold: (method: string, path: string) => HeldRequest;
  /** Changes who the requests come from (an administrator whose right is removed mid-visit becomes `dealerUser`). */
  setCaller: (caller: FakeAdminCaller) => void;
  /** Someone else changes a stored setting (a new row version), creates it, or (value null) removes it. */
  changeSettingElsewhere: (key: string, rooftopId: string | null, value: string | null) => void;
  /** Staff change the contract (the entitlement periods every read and the settings clamp see from now on). */
  setEntitlements: (next: AdminEntitlement[]) => void;
  /**
   * Replaces the stored history (as given; answered newest first by `at`). The fake's own writes add rows as the server does: a setting set,
   * changed or cleared (not a same-value write), a key entry that changed the connection (accepted or refused), a session started or ended.
   * `changeSettingElsewhere`, `setEntitlements` and `setStatus` add none.
   */
  setHistory: (rows: AdminHistory[]) => void;
  /** The people the fake answers from (`options.people`, or the default), changed by its People writes. */
  people: FakePeople;
}

const defaultReason = "Walk the dealer through the keys screen";
const sessionLifetimeMs = 30 * 60_000;
const sessionMaximumMs = 8 * 60 * 60_000;
const maxHistoryTake = 200;
const defaultHistoryTake = 50;
const guid = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const emptyGuid = "00000000-0000-0000-0000-000000000000";
/** `SettingsCatalog.MaxValueLength`. */
const maxSettingLength = 500;

/** `SettingsCatalog.ParseTime` ("HH:mm" or "H:mm"), as "HH:mm", or undefined. */
function parseTime(value: string): string | undefined {
  const match = /^(\d{1,2}):(\d{2})$/.exec(value.trim());
  if (match === null || Number(match[1]) > 23 || Number(match[2]) > 59) return undefined;
  return `${(match[1] ?? "").padStart(2, "0")}:${match[2] ?? ""}`;
}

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

const historyEntityTypes: Readonly<Record<AdminHistory["what"], string>> = {
  Setting: "TenantSetting",
  ContractLimit: "TenantEntitlement",
  Connection: "ProviderConnection",
  AccountStatus: "Tenant",
  StaffView: "ImpersonationSession",
  Person: "User",
};

/** The actor the server shows for anything DealerDynamo staff did. */
export const staffActor = "DealerDynamo staff";

/**
 * A made-up history row, in the server's shape: by default a group setting changed by "Dana Example" at `fakeServerNow`. `entityType`
 * follows `what`; `AccountStatus` and `StaffView` rows default to staff, as on the server.
 */
export function historyRow(overrides: Partial<AdminHistory> = {}): AdminHistory {
  const what = overrides.what ?? "Setting";
  const staffOnly = what === "AccountStatus" || what === "StaffView";
  return {
    at: fakeServerNow.toISOString(),
    action: "Update",
    entityType: historyEntityTypes[what],
    actor: staffOnly ? staffActor : "Dana Example",
    what,
    settingKey: what === "Setting" ? "QuietHoursStart" : null,
    rooftopId: null,
    person: null,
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

/** `DealerReasonCodes`' message for `account-changed`: the title of its 409. */
const accountChangedTitle =
  "These keys belong to another provider account than the connected one. Contact DealerDynamo support to change accounts.";

/** The key codes `DealerReasonCodes` passes through to the dealer; any other stored code is shown as `provider-error`. */
const listedKeyCodes = new Set([
  "twilio-auth-failed",
  "twilio-account-not-active",
  "twilio-account-mismatch",
  "twilio-key-scope-missing",
  "sendgrid-auth-failed",
  "sendgrid-scope-missing",
  "provider-unreachable",
  "account-changed",
]);
const describedKeyCode = (code: string) => (listedKeyCodes.has(code) ? code : "provider-error");

/** `ProviderConnectionService.ValidateCredentials`: the first problem with the credentials' shape, as the server words it. */
function credentialShapeProblem(provider: AdminConnection["provider"], credentials: Record<string, unknown>): { field: string; message: string } | undefined {
  const fields: [string, boolean][] = [
    ["twilioAuthToken", true],
    ["twilioApiKeySid", true],
    ["twilioApiKeySecret", true],
    ["sendGridApiKey", false],
  ];
  const given = (name: string) => credentials[name] !== undefined && credentials[name] !== null;
  for (const [name, twilio] of fields) {
    if (!given(name)) continue;
    const value = String(credentials[name]);
    if (twilio !== (provider === "Twilio")) return { field: `credentials.${name}`, message: `Not used by a ${provider} connection.` };
    if (value.trim() === "") return { field: `credentials.${name}`, message: "Must not be blank." };
    if (value.length > 512) return { field: `credentials.${name}`, message: "At most 512 characters." };
    // eslint-disable-next-line no-control-regex
    if (/^\s|\s$|[\u0000-\u001f\u007f-\u009f]/.test(value)) {
      return { field: `credentials.${name}`, message: "Must not contain control characters or start or end with whitespace." };
    }
  }
  if (provider === "Twilio") {
    if (!given("twilioAuthToken")) {
      return { field: "credentials.twilioAuthToken", message: "Required: Twilio signs webhooks with the auth token, even when sends use an API key." };
    }
    if (given("twilioApiKeySid") !== given("twilioApiKeySecret")) {
      return { field: given("twilioApiKeySid") ? "credentials.twilioApiKeySecret" : "credentials.twilioApiKeySid", message: "The API key SID and secret go together." };
    }
    return undefined;
  }
  return given("sendGridApiKey") ? undefined : { field: "credentials.sendGridApiKey", message: "Required." };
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
  let history: AdminHistory[] = [...(options.history ?? [])];
  const people = options.people ?? fakePeople();
  let sessions: Required<SessionFixture>[] = (options.sessions ?? []).map((s) => ({ endedAt: null, mine: true, reason: defaultReason, ...s }));
  const requests: AdminRequest[] = [];
  const holds = new Map<string, { arrive: () => void; released: Promise<void> }>();
  let keyRefusal: string | undefined;
  let anotherAccount = false;
  let collide = false;
  let loseStart = false;
  const races = new Set<"renew" | "end">();
  /** Kestrel's `Date` header on every answer of the session routes: the server's clock, to the second. */
  const dated = (response: Response): Response => {
    response.headers.set("Date", now().toUTCString());
    return response;
  };

  const same = (id: string | null | undefined) => id !== null && id !== undefined && id.toLowerCase() === tenantId.toLowerCase();
  const isRooftop = (id: string) => rooftops.some((r) => r.rooftopId.toLowerCase() === id.toLowerCase());
  const everyStore = options.everyStore ?? true;
  const crmConfigure = options.crmConfigure ?? true;
  /** `crm.configure` at every store of the dealer. */
  const configureEverywhere = everyStore && crmConfigure === true;
  let entitlements: AdminEntitlement[] = [...(options.entitlements ?? [])];
  /** `EffectiveSettings.BoolClamps`. */
  const clamps: Partial<Record<string, string>> = { "sms.enabled": "sms.included", "email.enabled": "email.included" };
  /** A store the caller's `crm.configure` covers (staff in a session: every store). */
  const inScope = (id: string) =>
    isRooftop(id) && (caller === "operator" || configureEverywhere || id.toLowerCase() === (rooftops[0]?.rooftopId ?? "").toLowerCase());
  const nowMs = () => now().getTime();
  /** The caller as the server's history names them: staff (always, in a session), else the dealership user's display name. */
  const actorName = () => (caller === "operator" ? staffActor : (options.callerName ?? "Dana Example"));
  /** A row the server's audit would write for this change, newest first (before the stored rows: the same `at` keeps it newer). */
  const addHistory = (row: Partial<AdminHistory>) => {
    history = [historyRow({ at: now().toISOString(), actor: actorName(), settingKey: null, ...row }), ...history];
  };

  /** An entitlement's value at a unit now, as the server resolves it: the store's period, then the group's, then the default. */
  const entitlementAt = (key: string, rooftopId: string | null, fallback: string) => {
    const covering = (level: string | null) =>
      entitlements.find(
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
    if (area === "settings" && caller !== "operator" && crmConfigure === false) {
      return forbidden("You do not have permission to do this.");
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
      let value = own?.value ?? group?.value ?? d.defaultValue;
      let source = own !== undefined ? "rooftop" : group !== undefined ? "tenant" : "default";
      // The entitlement clamp (EffectiveSettings.BoolClamps): a channel switch not already off reads off while its channel is not in
      // the contract at this level now (store period, group period, default false).
      const clampedBy = clamps[d.key];
      if (clampedBy !== undefined && value !== "false" && entitlementAt(clampedBy, rooftopId, "false") !== "true") {
        value = "false";
        source = "entitlement-clamped";
      }
      return {
        key: d.key,
        value,
        source,
        editable: d.tier === "Dealer" && fits,
        type: d.serverType,
        scope: d.scope,
        editableBy: d.tier,
        enumValues: d.control.type === "choice" ? d.control.options.map((o) => o.value) : null,
        rowVersion: find(d.key, level)?.rowVersion ?? null,
      };
    });

  /**
   * The value as the server would store it, or its refusal (`SettingsCatalog.Normalize`, then the key's validator with the other values
   * at the level as `rows` hold them, as `SettingsService` builds its context), with the server's own sentences.
   */
  function checkValue(key: string, raw: string, rooftopId: string | null, rows: readonly SettingRowFixture[]): { error: string } | { value: string } {
    const definition = settingCatalog.find((d) => d.key === key);
    if (definition === undefined) return { error: "Unknown setting." };
    let value = raw.trim();
    if (value.length === 0) return { error: "A value is required." };
    if (value.length > maxSettingLength) return { error: `At most ${String(maxSettingLength)} characters.` };
    // eslint-disable-next-line no-control-regex
    const control = definition.serverType === "PostalAddress" ? /[\u0000-\u0009\u000b\u000c\u000e-\u001f\u007f-\u009f]/ : /[\u0000-\u001f\u007f-\u009f]/;
    if (control.test(value)) return { error: "Control characters are not allowed." };
    switch (definition.serverType) {
      case "Int": {
        // C#'s int.TryParse: a 32-bit whole number.
        const n = Number(value);
        if (!/^[+-]?\d+$/.test(value) || n < -2147483648 || n > 2147483647) return { error: "Must be a whole number." };
        value = String(Number(value));
        break;
      }
      case "Bool": {
        const lower = value.toLowerCase();
        if (lower !== "true" && lower !== "false") return { error: "Must be true or false." };
        value = lower;
        break;
      }
      case "TimeOfDay": {
        const t = parseTime(value);
        if (t === undefined) return { error: "Must be a time of day, HH:mm." };
        value = t;
        break;
      }
      case "Enum": {
        const values = definition.control.type === "choice" ? definition.control.options.map((o) => o.value) : [];
        const match = values.find((v) => v.toLowerCase() === value.toLowerCase());
        if (match === undefined) return { error: `Must be one of ${values.join(", ")}.` };
        value = match;
        break;
      }
      default:
        break;
    }
    const effective = (other: string) => resolve(other, rooftopId, rows);
    const c = definition.control;
    if (key === "QuietHoursStart") {
      if (value < "08:00" || value >= "21:00") {
        return { error: "Quiet hours may only narrow the 08:00-21:00 window: the start must be from 08:00 and before 21:00." };
      }
      const end = parseTime(effective("QuietHoursEnd") ?? "") ?? "21:00";
      if (!(value < end)) return { error: `The start must be before the effective QuietHoursEnd (${end}); change the end first.` };
    } else if (key === "QuietHoursEnd") {
      if (value > "21:00" || value <= "08:00") {
        return { error: "Quiet hours may only narrow the 08:00-21:00 window: the end must be after 08:00 and at most 21:00." };
      }
      const start = parseTime(effective("QuietHoursStart") ?? "") ?? "08:00";
      if (!(start < value)) return { error: `The end must be after the effective QuietHoursStart (${start}); change the start first.` };
    } else if (key === "AppointmentReminderTemplateId") {
      if (!guid.test(value) || value === emptyGuid) return { error: "Must be an id (a GUID)." };
    } else if (c.type === "number") {
      const n = Number(value);
      if (n < c.min || n > c.max) return { error: `Must be between ${String(c.min)} and ${String(c.max)}.` };
    } else if (c.type === "text" && definition.serverType === "String" && value.length > c.maxLength) {
      return { error: `At most ${String(c.maxLength)} characters.` };
    }
    return { value };
  }

  /** `SettingsService.Resolve`: the store row (scope permitting), the group row (scope permitting), then the default, over `rows`. */
  function resolve(key: string, rooftopId: string | null, rows: readonly SettingRowFixture[]): string | null {
    const d = settingCatalog.find((x) => x.key === key);
    if (d === undefined) return null;
    const at = (level: string | null) => rows.find((r) => r.key === key && (r.rooftopId ?? "").toLowerCase() === (level ?? "").toLowerCase());
    const own = rooftopId !== null && d.scope !== "Tenant" ? at(rooftopId) : undefined;
    if (own !== undefined) return own.value;
    const group = d.scope !== "Rooftop" ? at(null) : undefined;
    return group?.value ?? d.defaultValue;
  }

  /**
   * `SettingsService.RooftopWindowConflictAsync`: a group quiet-hours value inherited by stores that override only the other key must
   * leave each of them a window inside 08:00-21:00.
   */
  function windowConflict(key: "QuietHoursStart" | "QuietHoursEnd", value: string): string | undefined {
    const otherKey = key === "QuietHoursStart" ? "QuietHoursEnd" : "QuietHoursStart";
    const conflicting = rooftops.filter((r) => {
      const own = settingRows.filter((s) => (s.rooftopId ?? "").toLowerCase() === r.rooftopId.toLowerCase() && (s.key === "QuietHoursStart" || s.key === "QuietHoursEnd"));
      const only = own.length === 1 ? own[0] : undefined;
      if (only?.key !== otherKey) return false;
      const theirs = parseTime(only.value);
      if (theirs === undefined) return false;
      const [start, end] = key === "QuietHoursStart" ? [value, theirs] : [theirs, value];
      return !(start >= "08:00" && end <= "21:00" && start < end);
    });
    if (conflicting.length === 0) return undefined;
    const names = conflicting.map((r) => r.name).sort(ordinal);
    return `Rooftop ${names.join(", ")} overrides only ${otherKey}; this tenant ${key} would leave its quiet-hours window empty or outside 08:00-21:00. Change that rooftop's ${otherKey} first.`;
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

  // People writes (user management Task 5): the same pipeline as every /api/admin write, then the server's own checks.
  const peopleWrites = peopleWriteHandlers({
    pipeline: (request) => pipeline(request, "admin"),
    people,
    rooftops: () => rooftops,
    now,
    dealerAdmin: () => caller === "dealerAdmin",
    addHistory,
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
        entitlements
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
    // People (user management): `isYou` only for a dealership administrator's own row; staff viewing as the dealer are nobody on the list.
    read("/api/admin/people", () => HttpResponse.json(people.list(caller === "dealerAdmin"))),
    read("/api/admin/people/options", () => HttpResponse.json(people.options(rooftops))),
    read("/api/admin/history", (request) => {
      const raw = new URL(request.url).searchParams.get("take");
      let take = defaultHistoryTake;
      if (raw !== null && raw !== "") {
        if (!/^-?\d+$/.test(raw)) return badQuery("take");
        take = Number(raw);
        if (take < 1) return invalid("take", `From 1 to ${String(maxHistoryTake)}.`);
      }
      // Newest first by `at` (a stable sort: the same moment keeps the stored order, as the server's CreatedAt and Id would).
      const ordered = [...history].sort((x, y) => Date.parse(y.at) - Date.parse(x.at));
      // As the server: a People entry names the person by their name now (the row keeps only their id).
      const named = ordered.map((row) => {
        const current = row.person === null ? undefined : people.people().find((p) => p.id.toLowerCase() === row.person?.personId.toLowerCase());
        return current === undefined || row.person === null ? row : { ...row, person: { ...row.person, personName: current.displayName } };
      });
      return HttpResponse.json(named.slice(0, Math.min(take, maxHistoryTake)));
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
      const shape = credentialShapeProblem(target.provider, credentials);
      if (shape !== undefined) return invalid(shape.field, shape.message);
      // `PutDealerSecretAsync`: the stale version is refused before the Twilio config is read.
      if (target.rowVersion === null || ifMatch.value !== quoted(target.rowVersion)) return stale();
      if (target.provider === "Twilio" && (options.twilioWithoutAccountSid ?? []).some((id) => id.toLowerCase() === target.id.toLowerCase())) {
        return invalid("config.accountSid", "The connection's config does not name the dealer's Twilio account.");
      }
      const replace = (changes: Partial<AdminConnection>): AdminConnection => {
        const changed = { ...target, ...changes, rowVersion: nextVersion() };
        connections = connections.map((c) => (c === target ? changed : c));
        return changed;
      };
      // `ProviderKeyVerifier`: anything but printable ASCII is refused as the provider would refuse it; then the provider's answer.
      const values = Object.values(credentials).filter((v): v is string => typeof v === "string");
      const printable = values.every((v) => /^[!-~]*$/.test(v));
      const refusal = !printable ? (target.provider === "Twilio" ? "twilio-auth-failed" : "sendgrid-auth-failed") : keyRefusal;
      keyRefusal = undefined;
      if (refusal !== undefined) {
        // The raw code in the answer; the list shows it through `DealerReasonCodes.Describe`.
        const code = describedKeyCode(refusal);
        // The refusal commits LastError as the user; an unchanged row writes no audit row (so no history row).
        if (target.lastErrorCode !== code) addHistory({ what: "Connection", action: "Update", rooftopId: target.rooftopId });
        const changed = replace({ lastErrorCode: code });
        return problemResponse(
          400,
          "validation-failed",
          "The request is not valid.",
          { detail: "One or more fields are invalid.", errors: { credentials: refusal } },
          { ETag: quoted(changed.rowVersion ?? "") },
        );
      }
      if (anotherAccount && target.secretHint !== null) {
        anotherAccount = false;
        if (target.lastErrorCode !== "account-changed") addHistory({ what: "Connection", action: "Update", rooftopId: target.rooftopId });
        const changed = replace({ lastErrorCode: "account-changed" });
        return problemResponse(409, "conflict", accountChangedTitle, { reasonCode: "account-changed" }, { ETag: quoted(changed.rowVersion ?? "") });
      }
      anotherAccount = false;
      if (collide && target.status === "AuthFailed") {
        collide = false;
        return problemResponse(409, "conflict", "Another connection is already active for this rooftop (or the tenant) and channel; disable it first.");
      }
      const primary = String(target.provider === "Twilio" ? credentials["twilioAuthToken"] : credentials["sendGridApiKey"]);
      const at = now().toISOString();
      const changed = replace({
        secretHint: primary.length > 8 ? primary.slice(-4) : "****",
        secretSetAt: at,
        secretSetBy: options.callerName ?? "Dana Example",
        lastVerifiedAt: at,
        lastErrorCode: null,
        status: target.status === "AuthFailed" ? "Active" : target.status,
      });
      addHistory({ what: "Connection", action: "Update", rooftopId: target.rooftopId });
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
      if (rooftopId === null && !(caller === "operator" || configureEverywhere)) return forbidden("Tenant-wide settings need crm.configure at every rooftop.");
      const ifMatch = readIfMatch(request);
      if (ifMatch.kind === "malformed") return stale();
      // Under a session the operator acts with the Dealer tier, as the dealer does.
      if (definition.tier !== "Dealer") return forbidden("This setting cannot be changed at your level.");
      if ((rooftopId === null && definition.scope === "Rooftop") || (rooftopId !== null && definition.scope === "Tenant")) {
        return invalid("rooftopId", "This setting is not set at this level: send a rooftopId for a rooftop setting, none for a tenant setting.");
      }
      const checked = checkValue(key, body.value, rooftopId, settingRows);
      if ("error" in checked) return invalid("value", checked.error);
      if (rooftopId === null && (key === "QuietHoursStart" || key === "QuietHoursEnd")) {
        const conflict = windowConflict(key, checked.value);
        if (conflict !== undefined) return invalid("value", conflict);
      }
      const target = find(key, rooftopId);
      if (target === undefined && ifMatch.kind === "value") return stale();
      if (target !== undefined && ifMatch.kind === "absent") return preconditionRequired();
      if (target !== undefined && ifMatch.kind === "value" && ifMatch.value !== quoted(target.rowVersion)) return stale();
      // The same value saves nothing on the server, so it writes no audit row.
      if (target?.value !== checked.value) {
        addHistory({ what: "Setting", action: target === undefined ? "Insert" : "Update", settingKey: key, rooftopId });
      }
      const saved: SettingRowFixture = { key, rooftopId, value: checked.value, rowVersion: nextVersion() };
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
      // The value the store will follow, checked as a write of it at the store would be, against the store's other values.
      const remaining = settingRows.filter((r) => r !== target);
      const fallback = resolve(key, rooftop.value, remaining);
      if (fallback !== null) {
        const checked = checkValue(key, fallback, rooftop.value, remaining);
        if ("error" in checked) {
          const typeOnly = /^(A value is required|At most 500|Control characters|Must be a whole number|Must be true or false|Must be a time of day|Must be one of)/;
          return invalid("value", typeOnly.test(checked.error) ? "The value this store would follow is not valid; change the group value first." : checked.error);
        }
      }
      settingRows = remaining;
      addHistory({ what: "Setting", action: "Delete", settingKey: key, rooftopId: target.rooftopId });
      return new HttpResponse(null, { status: 204 });
    }),

    http.get("/ops/tenants/:tenantId/impersonation", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      if (status === "Closed") return dated(HttpResponse.json([]));
      const open = sessions
        .filter((s) => s.endedAt === null && Date.parse(s.startedAt) <= nowMs() && Date.parse(s.expiresAt) > nowMs())
        .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt) || b.sessionId.localeCompare(a.sessionId));
      return dated(HttpResponse.json(open.map((s) => ({ sessionId: s.sessionId, startedAt: s.startedAt, expiresAt: s.expiresAt, mine: s.mine }))));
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
      addHistory({ what: "StaffView", action: "Ops:ImpersonationStart" });
      if (loseStart) {
        loseStart = false;
        return HttpResponse.error();
      }
      return dated(
        HttpResponse.json(
          { sessionId: session.sessionId, expiresAt: session.expiresAt },
          { status: 201, headers: { Location: `/ops/tenants/${tenantId}/impersonation/${session.sessionId}` } },
        ),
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
      if (races.delete("renew")) {
        // The row version check failed: a renew or end at the same moment.
        return problemResponse(409, "impersonation-expired", "The impersonation session has ended or reached its maximum length.", {
          detail: "Start a new session.",
        });
      }
      const expiresAt = new Date(Math.min(nowMs() + sessionLifetimeMs, max)).toISOString();
      sessions = sessions.map((s) => (s === session ? { ...s, expiresAt } : s));
      return dated(HttpResponse.json({ expiresAt }));
    }),

    http.delete("/ops/tenants/:tenantId/impersonation/:sessionId", async ({ request, params }) => {
      const passed = await pipeline(request, "ops", false, String(params["tenantId"]));
      if (passed === undefined || passed instanceof Response) return passed;
      const session = sessions.find((s) => s.sessionId.toLowerCase() === String(params["sessionId"]).toLowerCase());
      if (session === undefined) return notFound("The tenant or session was not found.");
      if (session.endedAt === null && races.delete("end")) {
        return problemResponse(409, "conflict", "The session changed meanwhile; end it again.");
      }
      if (session.endedAt === null) {
        const endedAt = now().toISOString();
        sessions = sessions.map((s) => (s === session ? { ...s, endedAt } : s));
        addHistory({ what: "StaffView", action: "Ops:ImpersonationEnd" });
      }
      return dated(new HttpResponse(null, { status: 204 }));
    }),
  ];

  return {
    handlers: [...handlers, ...peopleWrites.handlers],
    ...peopleWrites.controls,
    people,
    requests,
    impersonatedRequests: () => requests.filter((r) => r.impersonated),
    sessions: () => sessions,
    settingRows: () => settingRows,
    connections: () => connections,
    endSession: (sessionId) => {
      const endedAt = now().toISOString();
      if (sessions.some((s) => s.sessionId === sessionId && s.endedAt === null)) {
        history = [historyRow({ at: endedAt, what: "StaffView", action: "Ops:ImpersonationEnd" }), ...history];
      }
      sessions = sessions.map((s) => (s.sessionId === sessionId && s.endedAt === null ? { ...s, endedAt } : s));
    },
    setSessionExpiry: (sessionId, expiresAt) => {
      sessions = sessions.map((s) => (s.sessionId === sessionId ? { ...s, expiresAt } : s));
    },
    setSessionMine: (sessionId, mine) => {
      sessions = sessions.map((s) => (s.sessionId === sessionId ? { ...s, mine } : s));
    },
    loseNextStartResponse: () => {
      loseStart = true;
    },
    raceNext: (route) => {
      races.add(route);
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
    nextKeysCollide: () => {
      collide = true;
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
    setEntitlements: (next) => {
      entitlements = [...next];
    },
    setHistory: (rows) => {
      history = [...rows];
    },
    changeSettingElsewhere: (key, rooftopId, value) => {
      const kept = settingRows.filter((r) => !(r.key === key && (r.rooftopId ?? "").toLowerCase() === (rooftopId ?? "").toLowerCase()));
      settingRows = value === null ? kept : [...kept, { key, rooftopId, value, rowVersion: nextVersion() }];
    },
  };
}
